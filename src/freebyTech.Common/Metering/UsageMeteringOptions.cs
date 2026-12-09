namespace freebyTech.Common.Metering;

/// <summary>
/// The full metering configuration surface (bound from the "UsageMetering" config section, hot-reloadable
/// via <c>IOptionsMonitor</c>). Generic: tiers are opaque string keys, not a fixed enum — add as many as you
/// like in config with no code change.
/// </summary>
public sealed class UsageMeteringOptions
{
  public const string SectionName = "UsageMetering";

  /// <summary>Master kill-switch for the whole subsystem.</summary>
  public bool Enabled { get; set; } = true;

  /// <summary>Fallback enforcement when a bucket doesn't override it.</summary>
  public UsageEnforcementMode DefaultEnforcement { get; set; } = UsageEnforcementMode.Enforce;

  /// <summary>Percent at which state → <see cref="UsageState.Approaching"/>.</summary>
  public int WarnAtPercent { get; set; } = 80;

  /// <summary>Percent at which state → <see cref="UsageState.Critical"/>.</summary>
  public int CriticalAtPercent { get; set; } = 95;

  /// <summary>Quota window. Only "CalendarMonth" is implemented today.</summary>
  public string ResetCadence { get; set; } = "CalendarMonth";

  /// <summary>Reset boundary timezone. Locked to "UTC" for now; per-user-local deferred.</summary>
  public string ResetTimeZone { get; set; } = "UTC";

  /// <summary>The <see cref="Store"/> value for counts kept by the host's own <see cref="IUsageStore"/>.</summary>
  public const string SqlStore = "Sql";

  /// <summary>The <see cref="Store"/> value for counts kept by another service, reached through <see cref="IRemoteUsageClient"/>.</summary>
  public const string ApiStore = "Api";

  /// <summary>
  /// Where the counts live: "Sql" (the host's own <see cref="IUsageStore"/>, the default) or "Api"
  /// (another service's usage endpoints, through <see cref="IRemoteUsageClient"/>).
  /// </summary>
  public string Store { get; set; } = SqlStore;

  /// <summary>
  /// Whether each call goes to the store, or is served from memory and synced in the background.
  /// Buckets in <see cref="ForegroundBuckets"/> always go to the store.
  /// </summary>
  public UsageSyncMode SyncMode { get; set; } = UsageSyncMode.Foreground;

  /// <summary>
  /// Buckets that are checked and recorded against the store on every call, whatever
  /// <see cref="SyncMode"/> says. For calls expensive enough that serving a few extra is not acceptable.
  /// </summary>
  public List<string> ForegroundBuckets { get; set; } = new();

  /// <summary>How old an active user's count may get before the background sync reads it again.</summary>
  public int CounterCacheTtlSeconds { get; set; } = 5;

  /// <summary>How often the background sync runs: buffered increments are written this often.</summary>
  public int CounterFlushSeconds { get; set; } = 5;

  /// <summary>A buffered count nobody has touched for this long is dropped from memory.</summary>
  public int CounterIdleEvictSeconds { get; set; } = 3600;

  /// <summary>Settings for the built-in HTTP client used when <see cref="Store"/> is "Api".</summary>
  public UsageApiOptions Api { get; set; } = new();

  /// <summary>Whether <see cref="Store"/> is "Api".</summary>
  public bool UsesApiStore => string.Equals(Store, ApiStore, StringComparison.OrdinalIgnoreCase);

  /// <summary>Whether calls against this bucket are served from memory and synced in the background.</summary>
  public bool IsBuffered(string bucket)
  {
    if (SyncMode != UsageSyncMode.Background) return false;
    foreach (var foreground in ForegroundBuckets)
    {
      if (string.Equals(foreground, bucket, StringComparison.OrdinalIgnoreCase)) return false;
    }
    return true;
  }

  /// <summary>Whether to write the per-event detail log (adapter concern).</summary>
  public bool DetailLogEnabled { get; set; } = true;

  /// <summary>Prune window for the detail log.</summary>
  public int DetailLogRetentionDays { get; set; } = 90;

  /// <summary>Behavior if the meter is unavailable, unless a bucket overrides it.</summary>
  public UsageFailMode DefaultFailMode { get; set; } = UsageFailMode.Open;

  /// <summary>Tier assigned when no <see cref="TierMappings"/> entry matches the caller.</summary>
  public string DefaultTier { get; set; } = "free";

  /// <summary>Ordered privilege→tier rules; the highest-<see cref="TierMappingOption.Priority"/> match wins.</summary>
  public List<TierMappingOption> TierMappings { get; set; } = new();

  /// <summary>Per-tier limits, keyed by the opaque tier name.</summary>
  public Dictionary<string, TierOption> Tiers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Where the built-in <see cref="HttpUsageClient"/> finds the service that hosts the usage endpoints.
/// </summary>
public sealed class UsageApiOptions
{
  /// <summary>Base URL of that service, including any path prefix, e.g. "https://api.example.com/tiv".</summary>
  public string BaseUrl { get; set; } = string.Empty;

  /// <summary>Path of the check endpoint under <see cref="BaseUrl"/>.</summary>
  public string CheckPath { get; set; } = "usage/check";

  /// <summary>Path of the record endpoint under <see cref="BaseUrl"/>.</summary>
  public string RecordPath { get; set; } = "usage/record";
}

/// <summary>Maps a privilege the caller may hold to a tier, with a tie-breaking priority.</summary>
public sealed class TierMappingOption
{
  public string Privilege { get; set; } = string.Empty;
  public string Tier { get; set; } = string.Empty;
  public int Priority { get; set; }
}

/// <summary>A tier's limits. <see cref="Unlimited"/> bypasses every bucket (e.g. an admin tier).</summary>
public sealed class TierOption
{
  public bool Unlimited { get; set; }
  public Dictionary<string, BucketLimitOption> Buckets { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Per-bucket limit config. Any dimension left null is unlimited (not gated). Enforcement/warn/fail-mode
/// fall back to the global defaults when null. Also the shape a per-user override supplies.
/// </summary>
public sealed class BucketLimitOption
{
  public UsageEnforcementMode? Enforcement { get; set; }
  public long? CallsPerMonth { get; set; }
  public long? TokensPerMonth { get; set; }
  public long? CostCentsPerMonth { get; set; }
  public int? WarnAtPercent { get; set; }
  public UsageFailMode? FailMode { get; set; }
}
