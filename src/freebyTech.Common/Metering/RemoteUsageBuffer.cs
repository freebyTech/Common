using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace freebyTech.Common.Metering;

/// <summary>
/// The in-memory side of background sync for a host whose counts live in another service ("Api").
/// For each (caller, bucket) it holds the last check result that service gave and the usage recorded
/// in this process since. A check is answered from the two; a record adds to the increment; neither
/// makes a request after the caller's first call. <see cref="SyncAsync"/> posts the increments and
/// reads the allowance back, as each caller. One instance per process.
/// </summary>
/// <remarks>
/// The other service authenticates each call as the user, so the caller's latest bearer token is kept
/// with their entry while it has something to sync, and cleared once it has not.
/// </remarks>
public sealed class RemoteUsageBuffer
{
  /// <summary>How many callers are synced at the same time.</summary>
  private const int SyncConcurrency = 8;

  /// <summary>
  /// After this many failed syncs in a row an entry stops trying until its caller's next call, which
  /// brings a fresh token. Stops an expired token from being retried every pass.
  /// </summary>
  private const int MaxFailedSyncs = 3;

  private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
  private readonly TimeProvider _time;

  /// <summary>
  /// Constructor. <paramref name="timeProvider"/> is for tests; the system clock is used when it is not given.
  /// </summary>
  public RemoteUsageBuffer(TimeProvider? timeProvider = null)
  {
    _time = timeProvider ?? TimeProvider.System;
  }

  /// <summary>How many (caller, bucket) allowances are held.</summary>
  public int Count => _entries.Count;

  /// <summary>
  /// Whether the caller may make another call, from memory. The caller's first call (and the first
  /// after the month has turned) asks the other service; later calls do not.
  /// </summary>
  public async Task<UsageCheckResult> CheckAsync(UsageCaller caller, string bucket, IRemoteUsageClient client, CancellationToken cancellationToken = default)
  {
    while (true)
    {
      var entry = EntryFor(caller, bucket);
      bool load;
      lock (entry.Gate)
      {
        if (entry.Evicted) continue;

        Touch(entry, caller);
        load = entry.Last == null || _time.GetUtcNow() >= entry.Last.ResetAtUtc;
        if (!load) return Apply(entry.Last!, entry.InFlight.Plus(entry.Pending));
      }

      // Outside the lock: two first calls at once may both ask, which is harmless.
      var loaded = await client.CheckAsync(caller, bucket, cancellationToken);
      lock (entry.Gate)
      {
        entry.Last = loaded;
        entry.RefreshedAt = _time.GetUtcNow();
        return Apply(loaded, entry.InFlight.Plus(entry.Pending));
      }
    }
  }

  /// <summary>
  /// Adds usage to the caller's count in memory, to be posted on the next sync.
  /// </summary>
  public void Add(UsageCaller caller, UsageRecord record)
  {
    while (true)
    {
      var entry = EntryFor(caller, record.Bucket);
      lock (entry.Gate)
      {
        if (entry.Evicted) continue;

        Touch(entry, caller);
        entry.Pending = entry.Pending.Plus(record);
        return;
      }
    }
  }

  /// <summary>
  /// One sync pass: posts every waiting increment, re-reads the allowance of callers active since
  /// their last refresh, and drops entries nobody has touched for a while. With
  /// <paramref name="flushOnly"/> (shutdown) only the posts are made. Returns how many increments
  /// were posted.
  /// </summary>
  public async Task<int> SyncAsync(IRemoteUsageClient client, UsageMeteringOptions options, ILogger logger, bool flushOnly = false, CancellationToken cancellationToken = default)
  {
    var maxAge = TimeSpan.FromSeconds(Math.Max(0, options.CounterCacheTtlSeconds));
    var maxIdle = TimeSpan.FromSeconds(Math.Max(0, options.CounterIdleEvictSeconds));
    var now = _time.GetUtcNow();
    var work = new List<(Entry Entry, UsageCaller Caller, BucketCounters ToWrite)>();

    foreach (var pair in _entries)
    {
      var entry = pair.Value;
      lock (entry.Gate)
      {
        if (entry.Evicted) continue;

        if (!entry.Pending.IsZero && entry.Caller != null)
        {
          entry.InFlight = entry.Pending;
          entry.Pending = BucketCounters.Zero;
          work.Add((entry, entry.Caller, entry.InFlight));
        }
        else if (flushOnly)
        {
          continue;
        }
        else if (entry.ReadSinceRefresh && entry.Caller != null && now - entry.RefreshedAt >= maxAge)
        {
          work.Add((entry, entry.Caller, BucketCounters.Zero));
        }
        else if (now - entry.TouchedAt >= maxIdle)
        {
          // An increment that could never be posted (its token expired) is given up here.
          entry.Evicted = true;
          _entries.TryRemove(pair);
        }
      }
    }

    if (work.Count == 0) return 0;

    var posted = 0;
    using var gate = new SemaphoreSlim(SyncConcurrency);
    await Task.WhenAll(work.Select(async item =>
    {
      await gate.WaitAsync(CancellationToken.None);
      try
      {
        if (await SyncOneAsync(item.Entry, item.Caller, item.ToWrite, client, logger, cancellationToken) && !item.ToWrite.IsZero)
        {
          Interlocked.Increment(ref posted);
        }
      }
      finally
      {
        gate.Release();
      }
    }));
    return posted;
  }

  private async Task<bool> SyncOneAsync(Entry entry, UsageCaller caller, BucketCounters toWrite, IRemoteUsageClient client, ILogger logger, CancellationToken cancellationToken)
  {
    try
    {
      // Recording returns the check result that follows from it, so a post is also the read-back.
      var result = toWrite.IsZero
        ? await client.CheckAsync(caller, entry.Bucket, cancellationToken)
        : await client.RecordAsync(caller, new UsageRecord(entry.Bucket, toWrite.Calls, toWrite.Tokens, toWrite.CostCents), cancellationToken);

      lock (entry.Gate)
      {
        entry.Last = result;
        entry.InFlight = BucketCounters.Zero;
        entry.FailedSyncs = 0;
        entry.RefreshedAt = _time.GetUtcNow();
        // A call that arrived meanwhile keeps the entry active; otherwise the token is no longer needed.
        entry.ReadSinceRefresh = !entry.Pending.IsZero;
        if (!entry.ReadSinceRefresh) entry.Caller = null;
      }
      return true;
    }
    catch (Exception error)
    {
      // Nothing is lost: the increment goes back to wait for the next pass.
      lock (entry.Gate)
      {
        entry.Pending = entry.Pending.Plus(entry.InFlight);
        entry.InFlight = BucketCounters.Zero;
        if (++entry.FailedSyncs >= MaxFailedSyncs) entry.Caller = null;
      }
      logger.LogWarning(error, "Usage for bucket {Bucket} could not be synced with the usage service; it will be retried.", entry.Bucket);
      return false;
    }
  }

  /// <summary>
  /// The check result that follows from the other service's last answer plus usage it has not been
  /// told about yet: the same limits, with the extra usage counted.
  /// </summary>
  public static UsageCheckResult Apply(UsageCheckResult last, BucketCounters extra)
  {
    if (extra.IsZero || last.Dimensions.Count == 0) return last;

    var over = false;
    var worst = last.State == UsageState.Blocked ? UsageState.Critical : last.State;
    var dimensions = new List<DimensionUsage>(last.Dimensions.Count);
    foreach (var dimension in last.Dimensions)
    {
      var used = dimension.Used + Extra(extra, dimension.Name);
      var percent = UsageDecider.Percent(used, dimension.Limit);
      var state = dimension.Limit != null && percent >= 100 ? UsageState.Critical : dimension.State == UsageState.Blocked ? UsageState.Critical : dimension.State;
      over |= dimension.Limit != null && percent >= 100;
      if (state > worst) worst = state;
      dimensions.Add(new DimensionUsage(dimension.Name, used, dimension.Limit, percent, state));
    }

    var blocked = !last.Allowed || (over && last.Enforcement == UsageEnforcementMode.Enforce);
    return new UsageCheckResult
    {
      Allowed = !blocked,
      State = blocked ? UsageState.Blocked : worst,
      Bucket = last.Bucket,
      Tier = last.Tier,
      Enforcement = last.Enforcement,
      ResetAtUtc = last.ResetAtUtc,
      Dimensions = dimensions
    };
  }

  private static long Extra(BucketCounters extra, string dimension)
  {
    if (string.Equals(dimension, "calls", StringComparison.OrdinalIgnoreCase)) return extra.Calls;
    if (string.Equals(dimension, "tokens", StringComparison.OrdinalIgnoreCase)) return extra.Tokens;
    if (string.Equals(dimension, "costCents", StringComparison.OrdinalIgnoreCase)) return extra.CostCents;
    return 0;
  }

  private void Touch(Entry entry, UsageCaller caller)
  {
    entry.Caller = caller;
    entry.FailedSyncs = 0;
    entry.TouchedAt = _time.GetUtcNow();
    entry.ReadSinceRefresh = true;
  }

  private Entry EntryFor(UsageCaller caller, string bucket)
  {
    return _entries.GetOrAdd($"{caller.Key}|{bucket.ToLowerInvariant()}", _ => new Entry(bucket));
  }

  private sealed class Entry
  {
    public Entry(string bucket)
    {
      Bucket = bucket;
    }

    public object Gate { get; } = new();
    public string Bucket { get; }

    /// <summary>The caller's latest credentials, kept only while there is something to sync.</summary>
    public UsageCaller? Caller { get; set; }

    /// <summary>The other service's last answer.</summary>
    public UsageCheckResult? Last { get; set; }

    /// <summary>Usage recorded here that the other service has not been told about yet.</summary>
    public BucketCounters Pending { get; set; } = BucketCounters.Zero;

    /// <summary>The part of the increment being posted right now.</summary>
    public BucketCounters InFlight { get; set; } = BucketCounters.Zero;

    public int FailedSyncs { get; set; }
    public bool Evicted { get; set; }
    public bool ReadSinceRefresh { get; set; }
    public DateTimeOffset RefreshedAt { get; set; }
    public DateTimeOffset TouchedAt { get; set; }
  }
}
