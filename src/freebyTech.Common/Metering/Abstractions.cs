namespace freebyTech.Common.Metering;

/// <summary>
/// Port: "does the current caller hold this privilege?" The host implements it (e.g. wrapping the app's
/// own privilege/claims check). Common.Web never learns the app's user model or privilege vocabulary.
/// </summary>
public interface IPrivilegeChecker
{
  bool Has(string privilege);
}

/// <summary>Port: the current caller's id. Host-supplied (from the authenticated principal).</summary>
public interface ICurrentUserAccessor
{
  bool IsAuthenticated { get; }
  Guid UserId { get; }
}

/// <summary>Resolves the caller's <see cref="UsageContext"/> (id + tier). A default data-driven
/// implementation ships in Common.Web; the host may replace it.</summary>
public interface IUsageContextResolver
{
  UsageContext Resolve();
}

/// <summary>
/// Port: the counter store. Reads the current period's counters and applies an increment. The default
/// in-memory implementation ships in Common.Web (self-testable); the host supplies a durable adapter.
/// </summary>
public interface IUsageStore
{
  BucketCounters GetCurrent(Guid userId, string bucket, DateTime periodStartUtc);
  BucketCounters Increment(Guid userId, UsageRecord record, DateTime periodStartUtc);

  /// <summary>
  /// Reads many counts at once, for the background sync. A key missing from the result is read as
  /// zero. The default reads them one at a time; a durable store should override it with one query.
  /// </summary>
  IReadOnlyDictionary<UsageCounterKey, BucketCounters> GetCurrentMany(IReadOnlyCollection<UsageCounterKey> keys)
  {
    var result = new Dictionary<UsageCounterKey, BucketCounters>(keys.Count);
    foreach (var key in keys)
    {
      result[key] = GetCurrent(key.UserId, key.Bucket, key.PeriodStartUtc);
    }
    return result;
  }

  /// <summary>
  /// Adds to many counts at once, for the background sync, and returns the new total of each count
  /// that was written. The caller retries whatever is missing from the result, so an increment must
  /// be in the result if and only if it was written; throw only when nothing was written. The
  /// default writes them one at a time; a durable store should override it with one statement.
  /// </summary>
  IReadOnlyDictionary<UsageCounterKey, BucketCounters> IncrementMany(IReadOnlyCollection<UsageIncrement> increments)
  {
    var result = new Dictionary<UsageCounterKey, BucketCounters>(increments.Count);
    foreach (var increment in increments)
    {
      try
      {
        var amount = increment.Amount;
        result[increment.Key] = Increment(increment.Key.UserId, new UsageRecord(increment.Key.Bucket, amount.Calls, amount.Tokens, amount.CostCents), increment.Key.PeriodStartUtc);
      }
      catch (Exception) when (result.Count > 0)
      {
        // Earlier increments were written, so say which; the caller retries the rest.
      }
    }
    return result;
  }
}

/// <summary>Port: per-user override limits for a bucket, or null if none. Host-supplied; default is no-op.</summary>
public interface IUsageOverrideStore
{
  BucketLimitOption? GetOverride(Guid userId, string bucket);

  /// <summary>
  /// Reads the overrides for many counts at once, for the background sync. A key missing from the
  /// result has no override. The default reads them one at a time; a durable store should override
  /// it with one query.
  /// </summary>
  IReadOnlyDictionary<UsageCounterKey, BucketLimitOption?> GetOverrides(IReadOnlyCollection<UsageCounterKey> keys)
  {
    var result = new Dictionary<UsageCounterKey, BucketLimitOption?>(keys.Count);
    foreach (var key in keys)
    {
      result[key] = GetOverride(key.UserId, key.Bucket);
    }
    return result;
  }
}

/// <summary>
/// Port: the current caller, for a host whose counts live in another service ("Api" store). The default
/// reads the signed-in user and their bearer token from the current HTTP request.
/// </summary>
public interface IUsageCallerAccessor
{
  /// <summary>The caller, or null when nobody is signed in.</summary>
  UsageCaller? Current { get; }
}

/// <summary>
/// Port: the usage endpoints of the service that keeps the counts ("Api" store). Both calls are made as
/// the given caller and throw when the service cannot be reached or refuses. The default,
/// <see cref="HttpUsageClient"/>, calls <c>usage/check</c> and <c>usage/record</c> over HTTP.
/// </summary>
public interface IRemoteUsageClient
{
  /// <summary>Asks whether the caller may make another call against the bucket.</summary>
  Task<UsageCheckResult> CheckAsync(UsageCaller caller, string bucket, CancellationToken cancellationToken = default);

  /// <summary>Adds usage to the caller's count and returns the check result that follows from it.</summary>
  Task<UsageCheckResult> RecordAsync(UsageCaller caller, UsageRecord record, CancellationToken cancellationToken = default);
}

/// <summary>
/// The metering facade the app uses: check a bucket before serving, record usage after. Where the counts
/// live and whether calls are buffered is configuration (<see cref="UsageMeteringOptions.Store"/> and
/// <see cref="UsageMeteringOptions.SyncMode"/>); code that uses this interface is the same either way.
/// Prefer the async methods: with the "Api" store the synchronous ones block on an HTTP call.
/// </summary>
public interface IUsageMeter
{
  UsageCheckResult Check(string bucket);
  void Record(UsageRecord record);

  /// <summary>Check a bucket before serving.</summary>
  Task<UsageCheckResult> CheckAsync(string bucket, CancellationToken cancellationToken = default) => Task.FromResult(Check(bucket));

  /// <summary>Record usage after serving.</summary>
  Task RecordAsync(UsageRecord record, CancellationToken cancellationToken = default)
  {
    Record(record);
    return Task.CompletedTask;
  }
}
