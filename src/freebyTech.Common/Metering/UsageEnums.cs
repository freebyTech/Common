namespace freebyTech.Common.Metering;

/// <summary>
/// How a bucket's quota is enforced. Resolved per (tier × bucket), falling back to the global default.
/// </summary>
public enum UsageEnforcementMode
{
  /// <summary>Not metered at all — no counting, no checking.</summary>
  Off,

  /// <summary>Counted and evaluated, but never blocked — over-limit is logged as a would-be-block.</summary>
  Monitor,

  /// <summary>Counted, evaluated, and blocked once a limit is reached.</summary>
  Enforce
}

/// <summary>
/// When a check or a record reaches the store (the database, or another service's usage endpoints).
/// </summary>
public enum UsageSyncMode
{
  /// <summary>Every check reads the store and every record writes it. Exact; costs a round trip each.</summary>
  Foreground,

  /// <summary>
  /// Checks and records work on counts held in memory. A background service writes the increments and
  /// reads the totals back every few seconds. A user at a limit can get a few extra calls through
  /// before the next sync; those calls are still counted.
  /// </summary>
  Background
}

/// <summary>What happens when the metering backend itself is unavailable for a bucket.</summary>
public enum UsageFailMode
{
  /// <summary>Allow the request through (never block real work on a meter outage). Default for CRUD.</summary>
  Open,

  /// <summary>Deny the request (cost-safe). Used for the Agent bucket.</summary>
  Closed
}

/// <summary>
/// The user-facing usage state for a bucket. Ordered so <c>Max()</c> across dimensions yields the worst.
/// </summary>
public enum UsageState
{
  Ok = 0,
  Approaching = 1,   // ≥ WarnAtPercent
  Critical = 2,      // ≥ CriticalAtPercent (or ≥100% while only monitoring)
  Blocked = 3        // ≥100% and enforcing
}
