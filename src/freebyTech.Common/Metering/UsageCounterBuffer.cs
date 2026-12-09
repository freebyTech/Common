using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace freebyTech.Common.Metering;

/// <summary>
/// The in-memory side of background sync for a host that owns the store ("Sql"). For each
/// (user, bucket, month) it holds the count last read from the store and the increment made in this
/// process since the last sync. A check reads their sum; a record adds to the increment; neither
/// touches the store after the first call. <see cref="Sync"/> writes the increments and reads the
/// totals back. One instance per process.
/// </summary>
public sealed class UsageCounterBuffer
{
  private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
  private readonly TimeProvider _time;

  /// <summary>
  /// Constructor. <paramref name="timeProvider"/> is for tests; the system clock is used when it is not given.
  /// </summary>
  public UsageCounterBuffer(TimeProvider? timeProvider = null)
  {
    _time = timeProvider ?? TimeProvider.System;
  }

  /// <summary>How many (user, bucket, month) counts are held.</summary>
  public int Count => _entries.Count;

  /// <summary>
  /// The user's current count and limit override, from memory. The first call for a user loads both
  /// from the stores given; later calls do not use them.
  /// </summary>
  public (BucketCounters Used, BucketLimitOption? Override) Read(Guid userId, string bucket, DateTime periodStartUtc, IUsageStore store, IUsageOverrideStore overrides)
  {
    while (true)
    {
      var entry = EntryFor(userId, bucket, periodStartUtc);
      lock (entry.Gate)
      {
        if (entry.Evicted) continue;

        Load(entry, store, overrides);
        entry.TouchedAt = _time.GetUtcNow();
        entry.ReadSinceRefresh = true;
        return (entry.Stored.Plus(entry.InFlight).Plus(entry.Pending), entry.Override);
      }
    }
  }

  /// <summary>
  /// Adds usage to the user's count in memory, to be written on the next sync.
  /// </summary>
  public void Add(Guid userId, UsageRecord record, DateTime periodStartUtc, IUsageStore store, IUsageOverrideStore overrides)
  {
    while (true)
    {
      var entry = EntryFor(userId, record.Bucket, periodStartUtc);
      lock (entry.Gate)
      {
        if (entry.Evicted) continue;

        Load(entry, store, overrides);
        entry.TouchedAt = _time.GetUtcNow();
        entry.ReadSinceRefresh = true;
        entry.Pending = entry.Pending.Plus(record);
        return;
      }
    }
  }

  /// <summary>
  /// One sync pass, in at most three batched calls to the stores: one write of every waiting
  /// increment, one read of the counts of users active since their last refresh, and one read of
  /// their overrides. Entries nobody has touched for a while are dropped. With
  /// <paramref name="flushOnly"/> (shutdown) only the write is done. Returns how many increments
  /// were written.
  /// </summary>
  public int Sync(IUsageStore store, IUsageOverrideStore overrides, UsageMeteringOptions options, ILogger logger, bool flushOnly = false)
  {
    var maxAge = TimeSpan.FromSeconds(Math.Max(0, options.CounterCacheTtlSeconds));
    var maxIdle = TimeSpan.FromSeconds(Math.Max(0, options.CounterIdleEvictSeconds));
    var now = _time.GetUtcNow();
    var writing = new List<Entry>();
    var reading = new List<Entry>();

    foreach (var pair in _entries)
    {
      var entry = pair.Value;
      lock (entry.Gate)
      {
        if (entry.Evicted || !entry.Loaded) continue;

        if (!entry.Pending.IsZero)
        {
          entry.InFlight = entry.Pending;
          entry.Pending = BucketCounters.Zero;
          writing.Add(entry);
        }
        else if (flushOnly)
        {
          continue;
        }
        else if (entry.ReadSinceRefresh && now - entry.RefreshedAt >= maxAge)
        {
          reading.Add(entry);
        }
        else if (now - entry.TouchedAt >= maxIdle)
        {
          entry.Evicted = true;
          _entries.TryRemove(pair);
        }
      }
    }

    var written = Write(writing, store, logger);
    // A written count came back with its new total, so only its override is left to refresh.
    var refreshed = new List<Entry>(written);
    if (reading.Count > 0)
    {
      try
      {
        var totals = store.GetCurrentMany(reading.Select(entry => entry.Key).ToList());
        foreach (var entry in reading)
        {
          lock (entry.Gate)
          {
            entry.Stored = totals.TryGetValue(entry.Key, out var total) ? total : BucketCounters.Zero;
          }
          refreshed.Add(entry);
        }
      }
      catch (Exception error)
      {
        logger.LogWarning(error, "Usage counts could not be re-read from the store; the counts in memory are kept.");
      }
    }

    RefreshOverrides(refreshed, overrides, logger);
    return written.Count;
  }

  private static List<Entry> Write(List<Entry> writing, IUsageStore store, ILogger logger)
  {
    var written = new List<Entry>(writing.Count);
    if (writing.Count == 0) return written;

    IReadOnlyDictionary<UsageCounterKey, BucketCounters>? totals = null;
    try
    {
      // The store adds to whatever is there and returns the new totals, so this is also the read-back.
      totals = store.IncrementMany(writing.Select(entry => new UsageIncrement(entry.Key, entry.InFlight)).ToList());
    }
    catch (Exception error)
    {
      logger.LogWarning(error, "Usage could not be written to the store; it will be retried on the next sync.");
    }

    foreach (var entry in writing)
    {
      lock (entry.Gate)
      {
        if (totals != null && totals.TryGetValue(entry.Key, out var total))
        {
          entry.Stored = total;
          written.Add(entry);
        }
        else
        {
          // Nothing is lost: the increment goes back to wait for the next pass.
          entry.Pending = entry.Pending.Plus(entry.InFlight);
        }
        entry.InFlight = BucketCounters.Zero;
      }
    }

    if (totals != null && written.Count < writing.Count)
    {
      logger.LogWarning("{Failed} of {Total} usage increments could not be written to the store; they will be retried on the next sync.", writing.Count - written.Count, writing.Count);
    }
    return written;
  }

  private void RefreshOverrides(List<Entry> refreshed, IUsageOverrideStore overrides, ILogger logger)
  {
    if (refreshed.Count == 0) return;

    IReadOnlyDictionary<UsageCounterKey, BucketLimitOption?>? found = null;
    try
    {
      found = overrides.GetOverrides(refreshed.Select(entry => entry.Key).ToList());
    }
    catch (Exception error)
    {
      logger.LogWarning(error, "Usage limit overrides could not be re-read; the ones in memory are kept.");
    }

    var now = _time.GetUtcNow();
    foreach (var entry in refreshed)
    {
      lock (entry.Gate)
      {
        if (found != null)
        {
          entry.Override = found.TryGetValue(entry.Key, out var ovr) ? ovr : null;
        }
        entry.RefreshedAt = now;
        // A call that arrived while the store was being read or written keeps the entry active.
        entry.ReadSinceRefresh = !entry.Pending.IsZero;
      }
    }
  }

  private void Load(Entry entry, IUsageStore store, IUsageOverrideStore overrides)
  {
    if (entry.Loaded) return;

    // Inside the entry's lock on purpose: only this user's own first calls wait on it.
    entry.Stored = store.GetCurrent(entry.UserId, entry.Bucket, entry.PeriodStartUtc);
    entry.Override = overrides.GetOverride(entry.UserId, entry.Bucket);
    entry.RefreshedAt = _time.GetUtcNow();
    entry.Loaded = true;
  }

  private Entry EntryFor(Guid userId, string bucket, DateTime periodStartUtc)
  {
    var key = $"{userId:N}|{periodStartUtc:yyyyMM}|{bucket.ToLowerInvariant()}";
    return _entries.GetOrAdd(key, _ => new Entry(userId, bucket, periodStartUtc));
  }

  private sealed class Entry
  {
    public Entry(Guid userId, string bucket, DateTime periodStartUtc)
    {
      UserId = userId;
      Bucket = bucket;
      PeriodStartUtc = periodStartUtc;
      Key = new UsageCounterKey(userId, bucket, periodStartUtc);
    }

    public UsageCounterKey Key { get; }

    public object Gate { get; } = new();
    public Guid UserId { get; }
    public string Bucket { get; }
    public DateTime PeriodStartUtc { get; }

    /// <summary>The count last read from the store.</summary>
    public BucketCounters Stored { get; set; } = BucketCounters.Zero;

    /// <summary>Usage recorded here that has not been written to the store yet.</summary>
    public BucketCounters Pending { get; set; } = BucketCounters.Zero;

    /// <summary>The part of the increment being written right now.</summary>
    public BucketCounters InFlight { get; set; } = BucketCounters.Zero;

    public BucketLimitOption? Override { get; set; }
    public bool Loaded { get; set; }
    public bool Evicted { get; set; }
    public bool ReadSinceRefresh { get; set; }
    public DateTimeOffset RefreshedAt { get; set; }
    public DateTimeOffset TouchedAt { get; set; }
  }
}
