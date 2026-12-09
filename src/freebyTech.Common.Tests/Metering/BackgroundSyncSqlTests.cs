using freebyTech.Common.Metering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace freebyTech.Common.Tests.Metering;

/// <summary>
/// Background sync for a host that owns the store: checks and records work on counts in memory, and
/// a sync pass writes the increments and reads the totals back in batches.
/// </summary>
public class BackgroundSyncSqlTests
{
  private static readonly Guid User = Guid.NewGuid();
  private static readonly DateTime Period = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

  internal sealed class ManualTime : TimeProvider
  {
    private DateTimeOffset _now = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(int seconds) => _now = _now.AddSeconds(seconds);
  }

  internal sealed class StaticOptions<T> : IOptionsMonitor<T>
  {
    public StaticOptions(T value) => CurrentValue = value;
    public T CurrentValue { get; }
    public T Get(string? name) => CurrentValue;
    public IDisposable? OnChange(Action<T, string?> listener) => null;
  }

  /// <summary>A store that counts how it is used and can be told to fail.</summary>
  private sealed class SpyStore : IUsageStore
  {
    private readonly InMemoryUsageStore _inner = new();
    public int Reads;
    public int Writes;
    public int BatchReads;
    public int BatchWrites;
    public bool FailWrites;
    public Func<UsageIncrement, bool>? Skip;

    public BucketCounters GetCurrent(Guid userId, string bucket, DateTime periodStartUtc)
    {
      Reads++;
      return _inner.GetCurrent(userId, bucket, periodStartUtc);
    }

    public BucketCounters Increment(Guid userId, UsageRecord record, DateTime periodStartUtc)
    {
      Writes++;
      return _inner.Increment(userId, record, periodStartUtc);
    }

    public IReadOnlyDictionary<UsageCounterKey, BucketCounters> GetCurrentMany(IReadOnlyCollection<UsageCounterKey> keys)
    {
      BatchReads++;
      return keys.ToDictionary(key => key, key => _inner.GetCurrent(key.UserId, key.Bucket, key.PeriodStartUtc));
    }

    public IReadOnlyDictionary<UsageCounterKey, BucketCounters> IncrementMany(IReadOnlyCollection<UsageIncrement> increments)
    {
      BatchWrites++;
      if (FailWrites) throw new InvalidOperationException("database is down");
      return increments
        .Where(increment => Skip?.Invoke(increment) != true)
        .ToDictionary(
          increment => increment.Key,
          increment => _inner.Increment(increment.Key.UserId, new UsageRecord(increment.Key.Bucket, increment.Amount.Calls, increment.Amount.Tokens, increment.Amount.CostCents), increment.Key.PeriodStartUtc));
    }

    /// <summary>Usage counted by another pod or service, straight into the store.</summary>
    public void CountedElsewhere(Guid userId, string bucket, long calls) => _inner.Increment(userId, new UsageRecord(bucket, calls), Period);

    public long Stored(Guid userId, string bucket) => _inner.GetCurrent(userId, bucket, Period).Calls;
  }

  private sealed class SpyOverrides : IUsageOverrideStore
  {
    public BucketLimitOption? Value;
    public int Reads;
    public int BatchReads;

    public BucketLimitOption? GetOverride(Guid userId, string bucket)
    {
      Reads++;
      return Value;
    }

    public IReadOnlyDictionary<UsageCounterKey, BucketLimitOption?> GetOverrides(IReadOnlyCollection<UsageCounterKey> keys)
    {
      BatchReads++;
      return keys.ToDictionary(key => key, _ => Value);
    }
  }

  private sealed class FixedResolver : IUsageContextResolver
  {
    public UsageContext Resolve() => new(User, "free");
  }

  private static UsageMeteringOptions Options(long limit = 3) => new()
  {
    SyncMode = UsageSyncMode.Background,
    ForegroundBuckets = { "agent" },
    Tiers =
    {
      ["free"] = new TierOption
      {
        Buckets =
        {
          ["mcp-tool"] = new BucketLimitOption { CallsPerMonth = limit },
          ["agent"] = new BucketLimitOption { CallsPerMonth = limit }
        }
      }
    }
  };

  private sealed class Rig
  {
    public ManualTime Time { get; } = new();
    public SpyStore Store { get; } = new();
    public SpyOverrides Overrides { get; } = new();
    public UsageMeteringOptions Options { get; }
    public UsageCounterBuffer Buffer { get; }
    public UsageService Meter { get; }

    public Rig(UsageMeteringOptions? options = null)
    {
      Options = options ?? BackgroundSyncSqlTests.Options();
      Buffer = new UsageCounterBuffer(Time);
      Meter = new UsageService(new FixedResolver(), Store, Overrides, new StaticOptions<UsageMeteringOptions>(Options), NullLogger<UsageService>.Instance, Buffer);
    }

    public int Sync(bool flushOnly = false) => Buffer.Sync(Store, Overrides, Options, NullLogger.Instance, flushOnly);
  }

  [Fact]
  public void Only_the_first_call_for_a_user_touches_the_store()
  {
    var rig = new Rig(Options(limit: 100));

    for (var i = 0; i < 10; i++)
    {
      Assert.True(rig.Meter.Check("mcp-tool").Allowed);
      rig.Meter.Record(new UsageRecord("mcp-tool"));
    }

    Assert.Equal(1, rig.Store.Reads);
    Assert.Equal(1, rig.Overrides.Reads);
    Assert.Equal(0, rig.Store.Writes + rig.Store.BatchWrites);
    Assert.Equal(0, rig.Store.Stored(User, "mcp-tool"));
  }

  [Fact]
  public void Usage_recorded_in_memory_counts_against_the_limit_at_once()
  {
    var rig = new Rig(Options(limit: 2));

    rig.Meter.Record(new UsageRecord("mcp-tool"));
    Assert.True(rig.Meter.Check("mcp-tool").Allowed);
    rig.Meter.Record(new UsageRecord("mcp-tool"));

    var check = rig.Meter.Check("mcp-tool");
    Assert.False(check.Allowed);
    Assert.Equal(2, check.Dimensions.Single(dimension => dimension.Name == "calls").Used);
  }

  [Fact]
  public void A_sync_writes_the_increment_once_in_one_batch()
  {
    var rig = new Rig(Options(limit: 100));
    rig.Store.CountedElsewhere(User, "mcp-tool", 5);
    for (var i = 0; i < 4; i++) rig.Meter.Record(new UsageRecord("mcp-tool"));

    Assert.Equal(1, rig.Sync());
    Assert.Equal(9, rig.Store.Stored(User, "mcp-tool"));
    Assert.Equal(1, rig.Store.BatchWrites);

    Assert.Equal(0, rig.Sync());
    Assert.Equal(9, rig.Store.Stored(User, "mcp-tool"));
    Assert.Equal(1, rig.Store.BatchWrites);
    Assert.Equal(9, rig.Meter.Check("mcp-tool").Dimensions.Single().Used);
  }

  [Fact]
  public void Many_users_are_written_and_read_back_in_single_batches()
  {
    var rig = new Rig(Options(limit: 100));
    var users = Enumerable.Range(0, 25).Select(_ => Guid.NewGuid()).ToList();
    foreach (var user in users)
    {
      rig.Buffer.Add(user, new UsageRecord("mcp-tool"), Period, rig.Store, rig.Overrides);
    }

    Assert.Equal(25, rig.Sync());
    Assert.Equal(1, rig.Store.BatchWrites);
    Assert.Equal(1, rig.Overrides.BatchReads);
    Assert.All(users, user => Assert.Equal(1, rig.Store.Stored(user, "mcp-tool")));

    // Read them all again so they count as active, then let the counts age.
    foreach (var user in users) rig.Buffer.Read(user, "mcp-tool", Period, rig.Store, rig.Overrides);
    rig.Time.Advance(6);
    rig.Sync();

    Assert.Equal(1, rig.Store.BatchReads);
    Assert.Equal(0, rig.Store.Writes);
  }

  [Fact]
  public void A_failed_write_is_retried_without_counting_twice()
  {
    var rig = new Rig(Options(limit: 100));
    rig.Meter.Record(new UsageRecord("mcp-tool"));
    rig.Meter.Record(new UsageRecord("mcp-tool"));

    rig.Store.FailWrites = true;
    Assert.Equal(0, rig.Sync());
    Assert.Equal(0, rig.Store.Stored(User, "mcp-tool"));
    // Still counted for the user while it waits.
    Assert.Equal(2, rig.Meter.Check("mcp-tool").Dimensions.Single().Used);

    rig.Meter.Record(new UsageRecord("mcp-tool"));
    rig.Store.FailWrites = false;
    Assert.Equal(1, rig.Sync());
    Assert.Equal(3, rig.Store.Stored(User, "mcp-tool"));
    Assert.Equal(3, rig.Meter.Check("mcp-tool").Dimensions.Single().Used);
  }

  [Fact]
  public void An_increment_the_store_did_not_report_as_written_is_retried()
  {
    var rig = new Rig(Options(limit: 100));
    var other = Guid.NewGuid();
    rig.Buffer.Add(User, new UsageRecord("mcp-tool"), Period, rig.Store, rig.Overrides);
    rig.Buffer.Add(other, new UsageRecord("mcp-tool", Calls: 2), Period, rig.Store, rig.Overrides);

    rig.Store.Skip = increment => increment.Key.UserId == other;
    Assert.Equal(1, rig.Sync());
    Assert.Equal(1, rig.Store.Stored(User, "mcp-tool"));
    Assert.Equal(0, rig.Store.Stored(other, "mcp-tool"));

    rig.Store.Skip = null;
    Assert.Equal(1, rig.Sync());
    Assert.Equal(1, rig.Store.Stored(User, "mcp-tool"));
    Assert.Equal(2, rig.Store.Stored(other, "mcp-tool"));
  }

  [Fact]
  public void Usage_counted_elsewhere_is_seen_after_the_next_sync_and_then_denies()
  {
    var rig = new Rig(Options(limit: 3));
    Assert.True(rig.Meter.Check("mcp-tool").Allowed);

    // Another pod takes the user to the limit. This pod does not know yet, so one more gets through.
    rig.Store.CountedElsewhere(User, "mcp-tool", 3);
    Assert.True(rig.Meter.Check("mcp-tool").Allowed);
    rig.Meter.Record(new UsageRecord("mcp-tool"));

    rig.Sync();

    // The extra call was still counted, and the user is now refused.
    Assert.Equal(4, rig.Store.Stored(User, "mcp-tool"));
    var check = rig.Meter.Check("mcp-tool");
    Assert.False(check.Allowed);
    Assert.Equal(UsageState.Blocked, check.State);
  }

  [Fact]
  public void A_count_is_read_back_only_for_a_user_active_since_the_last_refresh()
  {
    var rig = new Rig(Options(limit: 100));
    rig.Meter.Check("mcp-tool");
    rig.Store.CountedElsewhere(User, "mcp-tool", 7);

    // Too fresh to re-read.
    rig.Sync();
    Assert.Equal(0, rig.Store.BatchReads);

    rig.Time.Advance(6);
    rig.Sync();
    Assert.Equal(1, rig.Store.BatchReads);
    Assert.Equal(7, rig.Meter.Check("mcp-tool").Dimensions.Single().Used);

    // That check made the user active again: one more read, then silence while they are idle.
    rig.Time.Advance(6);
    rig.Sync();
    Assert.Equal(2, rig.Store.BatchReads);
    for (var i = 0; i < 5; i++)
    {
      rig.Time.Advance(6);
      rig.Sync();
    }
    Assert.Equal(2, rig.Store.BatchReads);
    Assert.Equal(1, rig.Store.Reads);
  }

  [Fact]
  public void An_idle_entry_is_dropped_after_the_idle_time_and_loads_again_on_the_next_call()
  {
    var rig = new Rig(Options(limit: 100));
    rig.Meter.Check("mcp-tool");
    rig.Sync();
    rig.Time.Advance(6);
    rig.Sync();

    rig.Time.Advance(3590);
    rig.Sync();
    Assert.Equal(1, rig.Buffer.Count);

    rig.Time.Advance(20);
    rig.Sync();
    Assert.Equal(0, rig.Buffer.Count);

    rig.Meter.Check("mcp-tool");
    Assert.Equal(2, rig.Store.Reads);
  }

  [Fact]
  public void An_entry_with_usage_waiting_is_written_not_dropped()
  {
    var rig = new Rig(Options(limit: 100));
    rig.Meter.Record(new UsageRecord("mcp-tool"));
    rig.Store.FailWrites = true;

    rig.Time.Advance(7200);
    rig.Sync();
    Assert.Equal(1, rig.Buffer.Count);

    rig.Store.FailWrites = false;
    rig.Sync();
    Assert.Equal(1, rig.Store.Stored(User, "mcp-tool"));
  }

  [Fact]
  public void A_foreground_bucket_goes_to_the_store_on_every_call()
  {
    var rig = new Rig(Options(limit: 100));

    for (var i = 0; i < 3; i++)
    {
      rig.Meter.Check("agent");
      rig.Meter.Record(new UsageRecord("agent"));
    }

    Assert.Equal(3, rig.Store.Stored(User, "agent"));
    Assert.Equal(3, rig.Store.Writes);
    Assert.Equal(3, rig.Store.Reads);
    Assert.Equal(0, rig.Buffer.Count);
  }

  [Fact]
  public void Foreground_mode_never_uses_the_buffer()
  {
    var options = Options(limit: 100);
    options.SyncMode = UsageSyncMode.Foreground;
    var rig = new Rig(options);

    rig.Meter.Check("mcp-tool");
    rig.Meter.Record(new UsageRecord("mcp-tool"));

    Assert.Equal(1, rig.Store.Stored(User, "mcp-tool"));
    Assert.Equal(0, rig.Buffer.Count);
  }

  [Fact]
  public void A_limit_override_is_held_in_memory_and_refreshed_by_the_sync()
  {
    var rig = new Rig(Options(limit: 1));
    rig.Meter.Record(new UsageRecord("mcp-tool"));
    Assert.False(rig.Meter.Check("mcp-tool").Allowed);

    // Support raises this user's limit.
    rig.Overrides.Value = new BucketLimitOption { CallsPerMonth = 50 };
    Assert.False(rig.Meter.Check("mcp-tool").Allowed);

    rig.Sync();
    Assert.True(rig.Meter.Check("mcp-tool").Allowed);
    Assert.Equal(1, rig.Overrides.Reads);
  }

  [Fact]
  public void A_flush_only_pass_writes_but_neither_reads_back_nor_drops()
  {
    var rig = new Rig(Options(limit: 100));
    var idle = Guid.NewGuid();
    rig.Buffer.Read(idle, "mcp-tool", Period, rig.Store, rig.Overrides);
    rig.Meter.Record(new UsageRecord("mcp-tool"));
    rig.Time.Advance(7200);

    Assert.Equal(1, rig.Sync(flushOnly: true));

    Assert.Equal(1, rig.Store.Stored(User, "mcp-tool"));
    Assert.Equal(0, rig.Store.BatchReads);
    Assert.Equal(2, rig.Buffer.Count);
  }

  [Fact]
  public void A_new_month_starts_a_new_count_and_the_old_one_is_still_written()
  {
    var rig = new Rig(Options(limit: 100));
    var january = Period.AddMonths(1);
    rig.Buffer.Add(User, new UsageRecord("mcp-tool", Calls: 2), Period, rig.Store, rig.Overrides);
    rig.Buffer.Add(User, new UsageRecord("mcp-tool", Calls: 1), january, rig.Store, rig.Overrides);

    Assert.Equal(2, rig.Sync());

    Assert.Equal(2, rig.Store.Stored(User, "mcp-tool"));
    Assert.Equal(1, rig.Buffer.Read(User, "mcp-tool", january, rig.Store, rig.Overrides).Used.Calls);
  }

  [Fact]
  public async Task Records_made_while_syncs_run_are_all_counted_exactly_once()
  {
    var time = new ManualTime();
    var store = new InMemoryUsageStore();
    var overrides = new NoOpUsageOverrideStore();
    var options = Options(limit: 1_000_000);
    var buffer = new UsageCounterBuffer(time);
    var users = Enumerable.Range(0, 8).Select(_ => Guid.NewGuid()).ToArray();
    using var stop = new CancellationTokenSource();

    var syncing = Task.Run(() =>
    {
      while (!stop.IsCancellationRequested) buffer.Sync(store, overrides, options, NullLogger.Instance);
    });
    await Task.WhenAll(users.Select(user => Task.Run(() =>
    {
      for (var i = 0; i < 2000; i++) buffer.Add(user, new UsageRecord("mcp-tool"), Period, store, overrides);
    })));
    stop.Cancel();
    await syncing;
    buffer.Sync(store, overrides, options, NullLogger.Instance, flushOnly: true);

    Assert.All(users, user => Assert.Equal(2000, store.GetCurrent(user, "mcp-tool", Period).Calls));
  }

  /// <summary>A store that only has the one-at-a-time methods, as a host's store does before it adds batches.</summary>
  private sealed class PlainStore : IUsageStore
  {
    private readonly InMemoryUsageStore _inner = new();
    public Guid? Failing;

    public BucketCounters GetCurrent(Guid userId, string bucket, DateTime periodStartUtc) => _inner.GetCurrent(userId, bucket, periodStartUtc);

    public BucketCounters Increment(Guid userId, UsageRecord record, DateTime periodStartUtc)
    {
      if (userId == Failing) throw new InvalidOperationException("row is locked");
      return _inner.Increment(userId, record, periodStartUtc);
    }
  }

  [Fact]
  public void A_store_without_batch_methods_still_syncs_and_a_single_failure_is_retried_alone()
  {
    var time = new ManualTime();
    IUsageStore store = new PlainStore();
    var overrides = new NoOpUsageOverrideStore();
    var options = Options(limit: 100);
    var buffer = new UsageCounterBuffer(time);
    var users = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
    foreach (var user in users) buffer.Add(user, new UsageRecord("mcp-tool"), Period, store, overrides);

    // Whichever is written first succeeds; a later one fails.
    var failing = users[1];
    ((PlainStore)store).Failing = failing;
    var written = buffer.Sync(store, overrides, options, NullLogger.Instance);

    ((PlainStore)store).Failing = null;
    written += buffer.Sync(store, overrides, options, NullLogger.Instance);

    Assert.Equal(3, written);
    Assert.All(users, user => Assert.Equal(1, store.GetCurrent(user, "mcp-tool", Period).Calls));
  }

  [Fact]
  public async Task The_sync_service_writes_through_a_scope_and_flushes_when_the_host_stops()
  {
    var store = new SpyStore();
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddScoped<IUsageStore>(_ => store);
    services.AddSingleton<ICurrentUserAccessor>(new FixedUser());
    services.AddSingleton<IPrivilegeChecker>(new NoPrivileges());
    services.AddUsageMetering(options =>
    {
      options.SyncMode = UsageSyncMode.Background;
      options.CounterFlushSeconds = 3600;
      options.Tiers["free"] = new TierOption { Buckets = { ["mcp-tool"] = new BucketLimitOption { CallsPerMonth = 100 } } };
    });
    await using var provider = services.BuildServiceProvider();
    var service = provider.GetServices<IHostedService>().OfType<UsageSyncService>().Single();

    await service.StartAsync(CancellationToken.None);
    using (var scope = provider.CreateScope())
    {
      var meter = scope.ServiceProvider.GetRequiredService<IUsageMeter>();
      Assert.IsType<UsageService>(meter);
      await meter.RecordAsync(new UsageRecord("mcp-tool"));
      await meter.RecordAsync(new UsageRecord("mcp-tool"));
    }
    Assert.Equal(0, store.Stored(User, "mcp-tool"));

    await service.SyncOnceAsync();
    Assert.Equal(2, store.Stored(User, "mcp-tool"));

    using (var scope = provider.CreateScope())
    {
      await scope.ServiceProvider.GetRequiredService<IUsageMeter>().RecordAsync(new UsageRecord("mcp-tool"));
    }
    await service.StopAsync(CancellationToken.None);
    Assert.Equal(3, store.Stored(User, "mcp-tool"));
  }

  private sealed class FixedUser : ICurrentUserAccessor
  {
    public bool IsAuthenticated => true;
    public Guid UserId => User;
  }

  private sealed class NoPrivileges : IPrivilegeChecker
  {
    public bool Has(string privilege) => false;
  }
}
