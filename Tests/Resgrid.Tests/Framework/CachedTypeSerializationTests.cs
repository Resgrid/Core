using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using FluentAssertions;
using NUnit.Framework;
using ProtoBuf;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Reporting;

namespace Resgrid.Tests.Framework
{
	/// <summary>
	/// ICacheProvider serializes with protobuf-net, so any type handed to RetrieveAsync needs a
	/// [ProtoContract]. Without one the write-back throws "No serializer for type ... is available", which the
	/// provider catches and logs — the caller still gets its data, so the only symptom is a cache that silently
	/// never populates plus a Fatal per request. These round-trips fail loudly at build time instead.
	/// </summary>
	[TestFixture]
	public class CachedTypeSerializationTests
	{
		private static T RoundTrip<T>(T value) =>
			ObjectSerialization.Deserialize<T>(ObjectSerialization.Serialize(value));

		// The root type of everything handed to ICacheProvider (Retrieve, RetrieveAsync, GetAsync) across Core, Providers,
		// Web and Workers, as of 2026-11-12 (re-swept 2026-12-06); a cached List<T> is listed as T, and string/int/bool roots
		// need no contract. PlatformReportingService's report DTOs have their own guard. Add the root here when caching a new type.
		private static readonly Type[] CachedRootTypes =
		{
			typeof(ActionLog), typeof(Address), typeof(Call), typeof(ChatbotDepartmentConfig), typeof(ChatChannel),
			typeof(MarineBuoyObservation), typeof(MarineForecastOffice), typeof(MarineStationList), typeof(MarineSurfForecastProduct),
			typeof(MarineTidePredictions), typeof(MarineWaterTemperature),
			typeof(Resgrid.Services.ChatPermissionService.GroupRosterCache), typeof(Coordinates), typeof(CustomState),
			typeof(Department), typeof(DepartmentApiKey), typeof(DepartmentCallPriority), typeof(DepartmentDataProtectionPolicy),
			typeof(DepartmentEmailBranding), typeof(DepartmentGroup), typeof(DepartmentLimits), typeof(DepartmentMember),
			typeof(DepartmentModuleSettings), typeof(DepartmentOperationLock), typeof(DepartmentProtectedDataEgressPolicy),
			typeof(DepartmentSetting), typeof(DepartmentSuppressStaffingInfo), typeof(FeatureFlag), typeof(FeatureFlagOverride),
			typeof(FeatureFlagPrerequisite), typeof(FeatureFlagTargetingRule), typeof(GifSearchResult),
			typeof(Resgrid.Model.Identity.IdentityUser), typeof(IncidentWeather), typeof(Resgrid.Model.Security.IpLocationResult),
			typeof(Payment), typeof(PersonName), typeof(Plan), typeof(PlanAddon), typeof(RecordsModuleState),
			typeof(ReferenceCacheEnvelope), typeof(ResponsePackage), typeof(RouteInformation), typeof(RunCard), typeof(ScheduledTask),
			typeof(TypeIconVariant), typeof(UnitTrackingAuthenticationResult), typeof(UnitTrackingCredential), typeof(UnitTrackingDevice),
			typeof(UserProfile), typeof(UserState), typeof(Resgrid.Model.Custom.ValidateUserForDepartmentResult),
			typeof(VisibilityPayloadUnits), typeof(VisibilityPayloadUsers), typeof(WeatherAlertSeverityCounts)
		};

		/// <summary>
		/// Walks every [ProtoMember] reachable from a cached root. A class without [ProtoContract] makes the cache write
		/// throw ("Type is not expected, and no contract can be inferred" / "No serializer for type ... is available"), which
		/// the provider logs as "Cache write failed for key ..." on every request while the key never caches. A non-zero
		/// value-type initializer without a matching [DefaultValue] is the quieter failure: protobuf-net never writes the
		/// zero, so a cached 0/false reads back as the initializer.
		/// </summary>
		[TestCaseSource(nameof(CachedRootTypes))]
		public void CachedType_EveryTypeInTheGraphIsProtobufSafe(Type root)
		{
			var problems = new List<string>();
			var seen = new HashSet<Type>();
			var pending = new Stack<Type>();
			pending.Push(root);

			while (pending.Count > 0)
			{
				var type = pending.Pop();
				if (!seen.Add(type))
					continue;

				if (!Attribute.IsDefined(type, typeof(ProtoBuf.ProtoContractAttribute), false))
				{
					problems.Add($"{type.FullName} has no [ProtoContract]");
					continue;
				}

				var instance = type.GetConstructor(Type.EmptyTypes) != null ? Activator.CreateInstance(type) : null;

				foreach (var property in type.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance))
				{
					// Declared attributes only, as protobuf-net reads them: an override does not inherit its base's [ProtoMember]
					// (IdentityUser.LockoutEnd, a DateTimeOffset, is left out that way on purpose).
					var member = (ProtoBuf.ProtoMemberAttribute)property.GetCustomAttributes(typeof(ProtoBuf.ProtoMemberAttribute), false).FirstOrDefault();
					if (member == null)
						continue;

					var propertyType = property.PropertyType;
					if (instance != null && property.CanRead && !member.IsRequired && (propertyType.IsPrimitive || propertyType.IsEnum || propertyType == typeof(decimal)))
					{
						var initial = property.GetValue(instance);
						var declared = (System.ComponentModel.DefaultValueAttribute)property.GetCustomAttributes(typeof(System.ComponentModel.DefaultValueAttribute), false).FirstOrDefault();
						if (!Equals(initial, Activator.CreateInstance(propertyType)) && !SameValue(declared?.Value, initial))
							problems.Add($"{type.Name}.{property.Name} initializes to {initial} without a matching [DefaultValue]");
					}

					foreach (var memberType in ProtobufMemberTypes(propertyType))
						pending.Push(memberType);
				}
			}

			problems.Should().BeEmpty($"{root.Name} is cached through ICacheProvider, which serializes it with protobuf-net");
		}

		/// <summary>[DefaultValue(true)] on a bool, [DefaultValue(1)] on an int, [DefaultValue((int)X.Y)] on an int or enum.</summary>
		private static bool SameValue(object declared, object initial) =>
			declared != null && (Equals(declared, initial) || (!(initial is bool) && !(declared is bool) && Convert.ToDecimal(declared) == Convert.ToDecimal(initial)));

		/// <summary>The types protobuf-net needs a contract for to write a member of this type.</summary>
		private static IEnumerable<Type> ProtobufMemberTypes(Type type)
		{
			type = Nullable.GetUnderlyingType(type) ?? type;

			if (type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal) || type == typeof(DateTime) ||
				type == typeof(TimeSpan) || type == typeof(Guid) || type == typeof(byte[]))
				return Enumerable.Empty<Type>();

			if (type.IsArray)
				return ProtobufMemberTypes(type.GetElementType());

			if (type.IsGenericType && typeof(System.Collections.IEnumerable).IsAssignableFrom(type))
				return type.GetGenericArguments().SelectMany(ProtobufMemberTypes);

			return new[] { type };
		}

		[Test]
		public void IncidentWeather_RoundTripsThroughTheCacheSerializer()
		{
			var generated = new DateTime(2026, 11, 12, 20, 15, 0, DateTimeKind.Utc);

			var result = RoundTrip(new IncidentWeather
			{
				Latitude = 39.7392m,
				Longitude = -104.9903m,
				Source = "National Weather Service",
				Attribution = "NOAA / National Weather Service",
				GeneratedAtUtc = generated,
				UpdatedAtUtc = generated.AddMinutes(-20),
				ExpiresAtUtc = generated.AddMinutes(10),
				Current = new IncidentWeatherObservation
				{
					StationId = "KDEN",
					Description = "Clear",
					ObservedAtUtc = generated.AddMinutes(-5),
					TemperatureCelsius = -2.5m,
					WindSpeedKph = 0m
				},
				HourlyForecast = new List<IncidentWeatherForecastPeriod>
				{
					new IncidentWeatherForecastPeriod
					{
						Number = 1, Name = "This Afternoon", StartsAtUtc = generated, EndsAtUtc = generated.AddHours(1), IsDaytime = true,
						TemperatureCelsius = 3m, PrecipitationProbabilityPercent = 0, WindSpeed = "10 mph", ShortForecast = "Sunny"
					},
					// NWS left the times off, so the provider fell back to MinValue.
					new IncidentWeatherForecastPeriod { Number = 2, StartsAtUtc = DateTime.MinValue, EndsAtUtc = DateTime.MinValue }
				},
				Overlays = new List<IncidentWeatherOverlay>
				{
					new IncidentWeatherOverlay { Id = "radar", Name = "Radar", OverlayType = "arcgis-export", DefaultOpacity = 0.6m, RefreshSeconds = 300 }
				}
			});

			result.Latitude.Should().Be(39.7392m);
			result.Longitude.Should().Be(-104.9903m);
			result.Source.Should().Be("National Weather Service");
			result.GeneratedAtUtc.Should().Be(generated);
			result.UpdatedAtUtc.Should().Be(generated.AddMinutes(-20));
			result.ExpiresAtUtc.Should().Be(generated.AddMinutes(10));
			// The panel JSON is built straight from this object: a hit must keep the "Z" a miss has.
			result.GeneratedAtUtc.Kind.Should().Be(DateTimeKind.Utc);
			result.UpdatedAtUtc.Value.Kind.Should().Be(DateTimeKind.Utc);
			result.ExpiresAtUtc.Kind.Should().Be(DateTimeKind.Utc);

			result.Current.StationId.Should().Be("KDEN");
			result.Current.ObservedAtUtc.Should().Be(generated.AddMinutes(-5));
			result.Current.ObservedAtUtc.Value.Kind.Should().Be(DateTimeKind.Utc);
			result.Current.TemperatureCelsius.Should().Be(-2.5m);
			result.Current.WindSpeedKph.Should().Be(0m);
			result.Current.WindGustKph.Should().BeNull();

			result.HourlyForecast.Should().HaveCount(2);
			var hour = result.HourlyForecast[0];
			hour.Name.Should().Be("This Afternoon");
			hour.StartsAtUtc.Should().Be(generated);
			hour.StartsAtUtc.Kind.Should().Be(DateTimeKind.Utc);
			hour.EndsAtUtc.Kind.Should().Be(DateTimeKind.Utc);
			hour.IsDaytime.Should().BeTrue();
			hour.PrecipitationProbabilityPercent.Should().Be(0);
			result.HourlyForecast[1].StartsAtUtc.Should().Be(DateTime.MinValue);

			var overlay = result.Overlays.Single();
			overlay.Id.Should().Be("radar");
			overlay.DefaultOpacity.Should().Be(0.6m);
			overlay.RefreshSeconds.Should().Be(300);
		}

		[TestCase(true)]
		[TestCase(false)] // IsEnabled initializes to true: a disabled device must not come back from the cache enabled
		public void UnitTrackingAuthenticationResult_RoundTripsThroughTheCacheSerializer(bool enabled)
		{
			var validFrom = new DateTime(2026, 11, 1, 6, 0, 0);

			var result = RoundTrip(new UnitTrackingAuthenticationResult
			{
				Device = new UnitTrackingDevice
				{
					UnitTrackingDeviceId = "device-1", DepartmentId = 42, UnitId = 7, DisplayName = "Engine 1 AVL", ProtocolKey = "osmand",
					DeviceIdentifier = "358000000000001", IsEnabled = enabled, SourcePriority = 0, LastStatus = (int)UnitTrackingDeviceStatus.Online,
					LastSeenOn = validFrom.AddDays(1), CreatedByUserId = "user-1", CreatedOn = validFrom
				},
				Credential = new UnitTrackingCredential
				{
					UnitTrackingCredentialId = "credential-1", UnitTrackingDeviceId = "device-1", AuthMode = 1, KeyPrefix = "rgt_ab12",
					SecretHash = "5f2b", ValidFrom = validFrom, RevokedOn = validFrom.AddDays(3), CreatedByUserId = "user-1", CreatedOn = validFrom
				}
			});

			result.Device.UnitTrackingDeviceId.Should().Be("device-1");
			result.Device.UnitId.Should().Be(7);
			result.Device.DeviceIdentifier.Should().Be("358000000000001");
			result.Device.IsEnabled.Should().Be(enabled);
			result.Device.IsDeleted.Should().BeFalse();
			result.Device.SourcePriority.Should().Be(0); // initializes to 100
			result.Device.LastStatus.Should().Be((int)UnitTrackingDeviceStatus.Online);
			result.Device.LastSeenOn.Should().Be(validFrom.AddDays(1));

			result.Credential.UnitTrackingCredentialId.Should().Be("credential-1");
			result.Credential.AuthMode.Should().Be(1);
			result.Credential.SecretHash.Should().Be("5f2b");
			result.Credential.ValidFrom.Should().Be(validFrom);
			result.Credential.ExpiresOn.Should().BeNull();
			result.Credential.RevokedOn.Should().Be(validFrom.AddDays(3));
		}

		[Test]
		public void UnitTrackingDeviceAndCredentials_RoundTripThroughTheCacheSerializer()
		{
			var device = RoundTrip(new UnitTrackingDevice { UnitTrackingDeviceId = "device-2", DepartmentId = 42, UnitId = 8 });
			device.IsEnabled.Should().BeTrue();
			device.SourcePriority.Should().Be(100);

			var credentials = RoundTrip(new List<UnitTrackingCredential>
			{
				new UnitTrackingCredential { UnitTrackingCredentialId = "credential-2", UnitTrackingDeviceId = "device-2", KeyPrefix = "rgt_cd34", ExpiresOn = new DateTime(2027, 1, 1) }
			});
			credentials.Single().KeyPrefix.Should().Be("rgt_cd34");
			credentials.Single().ExpiresOn.Should().Be(new DateTime(2027, 1, 1));
		}

		[Test]
		public void DepartmentApiKey_RoundTripsThroughTheCacheSerializer()
		{
			var created = new DateTime(2026, 10, 1, 12, 0, 0);

			var result = RoundTrip(new DepartmentApiKey
			{
				DepartmentApiKeyId = "key-1",
				DepartmentId = 42,
				Name = "Follow-up scheduling system",
				KeyPrefix = "rgk_ab12",
				SecretHash = "9c1e",
				Scopes = "calls:read units:read",
				AllowedIpRanges = "203.0.113.0/24",
				CreatedByUserId = "user-1",
				CreatedOn = created,
				ExpiresOn = created.AddYears(1),
				LastUsedOn = created.AddDays(2),
				LastUsedIp = "203.0.113.9"
			});

			result.DepartmentApiKeyId.Should().Be("key-1");
			result.DepartmentId.Should().Be(42);
			// AuthenticateAsync compares SecretHash after the cache read: without it every cached key would be rejected.
			result.SecretHash.Should().Be("9c1e");
			result.GetScopes().Should().BeEquivalentTo(DepartmentApiKeyScopes.Parse("calls:read units:read"));
			result.AllowedIpRanges.Should().Be("203.0.113.0/24");
			result.ExpiresOn.Should().Be(created.AddYears(1));
			result.LastUsedOn.Should().Be(created.AddDays(2));
			result.RevokedOn.Should().BeNull();
			result.IsActiveAt(created.AddDays(3)).Should().BeTrue();
		}

		[Test]
		public void IpLocationResult_RoundTripsThroughTheCacheSerializer()
		{
			var result = RoundTrip(new Resgrid.Model.Security.IpLocationResult { Country = "US", Region = "California", City = null });

			result.Country.Should().Be("US");
			result.Region.Should().Be("California");
			result.City.Should().BeNull();
			result.IsKnown.Should().BeTrue();
		}

		[Test]
		public void CallWithVideoFeeds_RoundTripsThroughTheCacheSerializer()
		{
			var added = new DateTime(2026, 11, 12, 9, 30, 0);

			var result = RoundTrip(new Call
			{
				CallId = 9,
				VideoFeeds = new List<CallVideoFeed>
				{
					new CallVideoFeed
					{
						CallVideoFeedId = "feed-1", CallId = 9, DepartmentId = 42, Name = "Drone 1", Url = "rtsp://203.0.113.5/live", FeedType = 2,
						Latitude = 39.1234567m, Longitude = -104.7654321m, AddedOn = added, SortOrder = 1, IsFlagged = true, FlaggedReason = "Graphic"
					}
				}
			});

			var feed = result.VideoFeeds.Single();
			feed.CallVideoFeedId.Should().Be("feed-1");
			feed.Name.Should().Be("Drone 1");
			feed.Url.Should().Be("rtsp://203.0.113.5/live");
			feed.FeedType.Should().Be(2);
			feed.FeedFormat.Should().BeNull();
			feed.Latitude.Should().Be(39.1234567m);
			feed.Longitude.Should().Be(-104.7654321m);
			feed.AddedOn.Should().Be(added);
			feed.IsFlagged.Should().BeTrue();
			feed.FlaggedReason.Should().Be("Graphic");
		}

		[TestCase(0)] // the value an initializer of 1 would lose without [DefaultValue(1)]
		[TestCase(1)]
		[TestCase(3)]
		public void CallAlarmLevel_RoundTripsThroughTheCacheSerializer(int alarmLevel)
		{
			RoundTrip(new Call { CallId = 1, AlarmLevel = alarmLevel }).AlarmLevel.Should().Be(alarmLevel);
		}

		[TestCase(0, 0)] // the values initializers of 3 and 30 would lose without [DefaultValue]
		[TestCase(3, 30)]
		[TestCase(5, 60)]
		public void ChatbotDepartmentConfigSessionLimits_RoundTripThroughTheCacheSerializer(int maxSessions, int ttlMinutes)
		{
			var result = RoundTrip(new ChatbotDepartmentConfig { Id = "config-1", DepartmentId = 42, MaxSessionsPerUser = maxSessions, SessionTtlMinutes = ttlMinutes });

			result.MaxSessionsPerUser.Should().Be(maxSessions);
			result.SessionTtlMinutes.Should().Be(ttlMinutes);
		}

		[TestCase(0)] // the value an initializer of 1 would lose without [DefaultValue]
		[TestCase(1)]
		[TestCase(4)]
		public void PackageRowAndDecisionNodeCounts_RoundTripThroughTheCacheSerializer(int value)
		{
			var package = RoundTrip(new List<ResponsePackage>
			{
				new ResponsePackage { ResponsePackageId = 1, Rows = new List<ResponsePackageRow> { new ResponsePackageRow { ResponsePackageRowId = 2, FillMode = value, RequiredCount = value } } }
			}).Single();

			package.Rows.Single().FillMode.Should().Be(value);
			package.Rows.Single().RequiredCount.Should().Be(value);

			var card = RoundTrip(new List<RunCard>
			{
				new RunCard
				{
					RunCardId = 3,
					AlarmLevels = new List<RunCardAlarmLevel>
					{
						new RunCardAlarmLevel { RunCardAlarmLevelId = 4, AlarmLevel = 1, DecisionNodes = new List<RunCardDecisionNode> { new RunCardDecisionNode { RunCardDecisionNodeId = 5, NodeKey = "root", IsRoot = true, RequiredCount = value } } }
					}
				}
			}).Single();

			card.AlarmLevels.Single().DecisionNodes.Single().RequiredCount.Should().Be(value);
		}

		[Test]
		public void GifSearchResultList_RoundTripsThroughTheCacheSerializer()
		{
			var source = new List<GifSearchResult>
			{
				new GifSearchResult
				{
					Id = "abc123",
					Title = "a gif",
					PreviewUrl = "https://media.giphy.com/preview.gif",
					GifUrl = "https://media.giphy.com/full.gif",
					Width = 480,
					Height = 270
				}
			};

			var result = RoundTrip(source);

			result.Should().HaveCount(1);
			result[0].Id.Should().Be("abc123");
			result[0].Title.Should().Be("a gif");
			result[0].PreviewUrl.Should().Be("https://media.giphy.com/preview.gif");
			result[0].GifUrl.Should().Be("https://media.giphy.com/full.gif");
			result[0].Width.Should().Be(480);
			result[0].Height.Should().Be(270);
		}

		[TestCase(-1)]
		[TestCase(0)] // Low: the value an initializer of -1 would lose without [DefaultValue(-1)]
		[TestCase(3)]
		public void CallPriorityBaseType_RoundTripsThroughTheCacheSerializer(int baseType)
		{
			var result = RoundTrip(new List<DepartmentCallPriority> { new DepartmentCallPriority { DepartmentCallPriorityId = 57, Name = "Structure Fire", BaseType = baseType } });

			result.Single().BaseType.Should().Be(baseType);
		}

		[Test]
		public void CallTypeId_RoundTripsThroughTheCacheSerializer()
		{
			RoundTrip(new Call { CallId = 1, Type = "Structure Fire", CallTypeId = 77 }).CallTypeId.Should().Be(77);
			RoundTrip(new Call { CallId = 2, Type = "Unknown" }).CallTypeId.Should().BeNull();
		}

		[TestCase(0, 0)] // no alerts: the common case, must still be a non-empty payload (empty reads as a miss)
		[TestCase(1, 0)]
		[TestCase(0, 3)]
		[TestCase(2, 5)]
		public void WeatherAlertSeverityCounts_RoundTripsThroughTheCacheSerializer(int extreme, int severe)
		{
			var payload = ObjectSerialization.Serialize(new WeatherAlertSeverityCounts { Extreme = extreme, Severe = severe });

			payload.Should().NotBeNullOrEmpty();

			var result = ObjectSerialization.Deserialize<WeatherAlertSeverityCounts>(payload);
			result.Extreme.Should().Be(extreme);
			result.Severe.Should().Be(severe);
		}

		[Test]
		public void RunCardList_RoundTripsThroughTheCacheSerializer()
		{
			var addedOn = new DateTime(2026, 8, 21, 12, 0, 0, DateTimeKind.Utc);
			var source = new List<RunCard>
			{
				new RunCard
				{
					RunCardId = 12,
					DepartmentId = 42,
					Name = "Structure Fire",
					Description = "First alarm assignment",
					IsDisabled = false,
					DispatchModeOverride = 1,
					AutoDispatchOverride = 0,
					MinimumStaffingLevelOverride = 2,
					HomeStationGroupId = 7,
					AddedOn = addedOn,
					AddedByUserId = "user-1",
					Triggers = new List<RunCardTrigger>
					{
						new RunCardTrigger { RunCardTriggerId = 1, RunCardId = 12, TriggerType = 2, Priority = 3, CallTypeId = 9 }
					},
					AlarmLevels = new List<RunCardAlarmLevel>
					{
						new RunCardAlarmLevel
						{
							RunCardAlarmLevelId = 5,
							RunCardId = 12,
							AlarmLevel = 1,
							Name = "Working Fire",
							UnitRequirements = new List<RunCardUnitRequirement>
							{
								new RunCardUnitRequirement { RunCardUnitRequirementId = 3, RunCardAlarmLevelId = 5, UnitTypeId = 4, RequiredCount = 2, SortOrder = 1 }
							},
							RoleRequirements = new List<RunCardRoleRequirement>
							{
								new RunCardRoleRequirement { RunCardRoleRequirementId = 8, RunCardAlarmLevelId = 5, PersonnelRoleId = 6, RequiredCount = 4, SortOrder = 1 }
							}
						}
					},
					AvailabilitySelections = new List<RunCardAvailabilitySelection>
					{
						new RunCardAvailabilitySelection
						{
							RunCardAvailabilitySelectionId = 2, RunCardId = 12, SelectionType = 1,
							UnitTypeId = 4, IsCustomState = true, StateId = 33
						}
					}
				}
			};

			var result = RoundTrip(source);

			result.Should().HaveCount(1);
			var card = result[0];
			card.RunCardId.Should().Be(12);
			card.DepartmentId.Should().Be(42);
			card.Name.Should().Be("Structure Fire");
			card.HomeStationGroupId.Should().Be(7);
			card.AddedOn.Should().Be(addedOn);

			card.Triggers.Should().HaveCount(1);
			card.Triggers.First().CallTypeId.Should().Be(9);

			card.AlarmLevels.Should().HaveCount(1);
			var level = card.AlarmLevels.First();
			level.Name.Should().Be("Working Fire");
			level.UnitRequirements.Should().HaveCount(1);
			level.UnitRequirements.First().RequiredCount.Should().Be(2);
			level.RoleRequirements.Should().HaveCount(1);
			level.RoleRequirements.First().PersonnelRoleId.Should().Be(6);

			card.AvailabilitySelections.Should().HaveCount(1);
			card.AvailabilitySelections.First().StateId.Should().Be(33);
			card.AvailabilitySelections.First().IsCustomState.Should().BeTrue();
		}

		// PlatformReportingService caches all four of these. Without contracts every widget load recomputed the report
		// and logged "Type is not expected, and no contract can be inferred: Resgrid.Model.Reporting.ResponseTimeReport".
		[TestCase(typeof(ResponseTimeReport))]
		[TestCase(typeof(DashboardReport))]
		[TestCase(typeof(UtilizationReport))]
		[TestCase(typeof(ParticipationReport))]
		public void PlatformReport_EveryTypeInTheGraphIsAProtoContract(Type root)
		{
			var missing = new List<string>();
			var seen = new HashSet<Type>();
			var pending = new Stack<Type>();
			pending.Push(root);

			while (pending.Count > 0)
			{
				var type = pending.Pop();
				if (!seen.Add(type))
					continue;

				if (!Attribute.IsDefined(type, typeof(ProtoContractAttribute)))
					missing.Add(type.FullName);

				foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
					.Where(p => Attribute.IsDefined(p, typeof(ProtoMemberAttribute))))
				{
					var propertyType = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
					if (propertyType.IsGenericType && typeof(System.Collections.IEnumerable).IsAssignableFrom(propertyType))
						propertyType = propertyType.GetGenericArguments()[0];

					if (propertyType.IsClass && propertyType != typeof(string))
						pending.Push(propertyType);
				}
			}

			missing.Should().BeEmpty("every type a cached report carries must be a [ProtoContract]");
		}

		[Test]
		public void ResponseTimeReport_RoundTripsThroughTheCacheSerializer()
		{
			var start = new DateTime(2026, 10, 14, 0, 0, 0, DateTimeKind.Utc);
			var end = new DateTime(2026, 11, 12, 23, 59, 59, DateTimeKind.Utc);
			var generated = new DateTime(2026, 11, 12, 20, 15, 30, DateTimeKind.Utc);

			var result = RoundTrip(new ResponseTimeReport
			{
				DepartmentId = 2948,
				StartUtc = start,
				EndUtc = end,
				GeneratedUtc = generated,
				Metrics = new List<ResponseTimeMetric>
				{
					new ResponseTimeMetric { Key = ReportingMetrics.TotalResponseSeconds, MeanSeconds = 402.5, P50Seconds = 410, P90Seconds = 700, SampleCount = 12, ThresholdSeconds = 360 },
					new ResponseTimeMetric { Key = ReportingMetrics.TurnoutSeconds, P90Seconds = 0, SampleCount = 3, ThresholdSeconds = 0, CompliancePercent = 0 }
				},
				Breakdowns = new List<ResponseTimeBreakdown>
				{
					new ResponseTimeBreakdown { Key = "byCallType", Items = new List<ResponseTimeBreakdownItem> { new ResponseTimeBreakdownItem { Label = "Fire", Id = 0, P90Seconds = 300, SampleCount = 4 } } }
				}
			});

			result.DepartmentId.Should().Be(2948);
			result.StartUtc.Should().Be(start);
			result.EndUtc.Should().Be(end);
			result.GeneratedUtc.Should().Be(generated);
			// A hit must keep the kind a miss has, or the JSON loses its "Z".
			result.StartUtc.Kind.Should().Be(DateTimeKind.Utc);
			result.GeneratedUtc.Kind.Should().Be(DateTimeKind.Utc);

			result.Metrics.Should().HaveCount(2);
			var total = result.Metrics[0];
			total.Key.Should().Be(ReportingMetrics.TotalResponseSeconds);
			total.MeanSeconds.Should().Be(402.5);
			total.P50Seconds.Should().Be(410);
			total.P90Seconds.Should().Be(700);
			total.SampleCount.Should().Be(12);
			total.ThresholdSeconds.Should().Be(360);
			total.CompliancePercent.Should().BeNull();

			// A set-but-zero nullable is not the same as unset.
			result.Metrics[1].ThresholdSeconds.Should().Be(0);
			result.Metrics[1].CompliancePercent.Should().Be(0);

			result.Breakdowns.Single().Items.Single().Id.Should().Be(0);
			result.Breakdowns.Single().Items.Single().Label.Should().Be("Fire");
		}

		[Test]
		public void ResponseTimeReport_WithNoMetrics_IsStillACacheHit()
		{
			// A department with no rollups yet: the empty-payload check would turn a zero-byte write into a miss forever.
			var payload = ObjectSerialization.Serialize(new ResponseTimeReport
			{
				StartUtc = new DateTime(2026, 10, 14, 0, 0, 0, DateTimeKind.Utc),
				EndUtc = new DateTime(2026, 11, 12, 0, 0, 0, DateTimeKind.Utc),
				GeneratedUtc = new DateTime(2026, 11, 12, 20, 0, 0, DateTimeKind.Utc)
			});

			payload.Should().NotBeNullOrEmpty();
			var result = ObjectSerialization.Deserialize<ResponseTimeReport>(payload);
			result.DepartmentId.Should().BeNull();
			result.Metrics.Should().BeEmpty();
			result.Breakdowns.Should().BeEmpty();
		}

		[Test]
		public void DashboardReport_RoundTripsThroughTheCacheSerializer()
		{
			var bucket = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);

			var result = RoundTrip(new DashboardReport
			{
				DepartmentId = null,
				StartUtc = bucket,
				EndUtc = bucket.AddMonths(1),
				Granularity = ReportGranularity.Month,
				GeneratedUtc = bucket.AddDays(11),
				TimeZone = "America/Toronto",
				Totals = new ReportTotals { CallsAllTime = 1000, CallsInWindow = 40, PersonnelTotal = 25, PersonnelAvailable = 10, UnitsCommitted = 2, DepartmentsTotal = 300, NewDepartmentsInWindow = 0 },
				Series = new List<MetricSeries>
				{
					new MetricSeries { Key = "calls", Granularity = ReportGranularity.Month, Points = new List<MetricPoint> { new MetricPoint(bucket, 0), new MetricPoint(bucket.AddMonths(1), 40) } }
				},
				Breakdowns = new List<Breakdown>
				{
					new Breakdown
					{
						Key = "unitsByStatus",
						Items = new List<BreakdownItem>
						{
							new BreakdownItem { Label = "Available", Id = 0, Count = 3, Availability = AvailabilityClass.Unknown },
							new BreakdownItem { Label = "Other", Count = 7, IsOther = true }
						}
					}
				}
			});

			result.DepartmentId.Should().BeNull();
			result.Granularity.Should().Be(ReportGranularity.Month);
			result.GeneratedUtc.Kind.Should().Be(DateTimeKind.Utc);
			// Per-caller, set after retrieval: never cached, or the next caller would see this one's zone.
			result.TimeZone.Should().BeNull();

			result.Totals.CallsAllTime.Should().Be(1000);
			result.Totals.CallsInWindow.Should().Be(40);
			result.Totals.PersonnelTotal.Should().Be(25);
			result.Totals.PersonnelAvailable.Should().Be(10);
			result.Totals.UnitsCommitted.Should().Be(2);
			result.Totals.DepartmentsTotal.Should().Be(300);
			result.Totals.NewDepartmentsInWindow.Should().Be(0);

			var points = result.Series.Single().Points;
			points.Should().HaveCount(2);
			points[0].BucketUtc.Should().Be(bucket);
			points[0].BucketUtc.Kind.Should().Be(DateTimeKind.Utc);
			points[0].Value.Should().Be(0);
			points[1].Value.Should().Be(40);

			var items = result.Breakdowns.Single().Items;
			items[0].Id.Should().Be(0);
			items[0].Availability.Should().Be(AvailabilityClass.Unknown);
			items[1].Id.Should().BeNull();
			items[1].Availability.Should().BeNull();
			items[1].IsOther.Should().BeTrue();
		}

		[Test]
		public void UtilizationAndParticipationReports_RoundTripThroughTheCacheSerializer()
		{
			var start = new DateTime(2026, 10, 14, 0, 0, 0, DateTimeKind.Utc);

			var utilization = RoundTrip(new UtilizationReport
			{
				DepartmentId = 7,
				StartUtc = start,
				EndUtc = start.AddDays(30),
				GeneratedUtc = start.AddDays(30),
				AggregateUhu = 0.25,
				PeakConcurrentCalls = 3,
				Units = new List<UnitUtilization> { new UnitUtilization { UnitId = 5, UnitName = "Engine 1", BusySeconds = 3600, InServiceSeconds = 14400, Uhu = 0.25, CallCount = 2 } },
				WorkloadByHour = new List<MetricPoint> { new MetricPoint(start.AddHours(13), 4) }
			});

			utilization.AggregateUhu.Should().Be(0.25);
			utilization.PeakConcurrentCalls.Should().Be(3);
			utilization.Units.Single().UnitName.Should().Be("Engine 1");
			utilization.Units.Single().Uhu.Should().Be(0.25);
			utilization.WorkloadByHour.Single().BucketUtc.Should().Be(start.AddHours(13));

			var participation = RoundTrip(new ParticipationReport
			{
				DepartmentId = 7,
				StartUtc = start,
				EndUtc = start.AddDays(30),
				GeneratedUtc = start.AddDays(30),
				CallsInWindow = 40,
				MembersWithExpiredCertifications = 1,
				Members = new List<MemberParticipation> { new MemberParticipation { UserId = "user-1", Name = "A Member", CallsResponded = 10, ResponseRate = 0.25, ExpiredCertifications = 1 } }
			});

			participation.CallsInWindow.Should().Be(40);
			participation.MembersWithExpiredCertifications.Should().Be(1);
			participation.Members.Single().UserId.Should().Be("user-1");
			participation.Members.Single().ResponseRate.Should().Be(0.25);
			participation.Members.Single().ExpiredCertifications.Should().Be(1);
		}
	}
}
