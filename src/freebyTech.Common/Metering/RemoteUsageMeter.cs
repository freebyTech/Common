using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace freebyTech.Common.Metering;

/// <summary>
/// The <see cref="IUsageMeter"/> for a host whose counts live in another service ("Api" store). The
/// other service resolves the tier and the limits; this only asks it and reports to it, as the
/// signed-in user. Foreground buckets make a request per check and per record; buckets in background
/// sync mode are answered from <see cref="RemoteUsageBuffer"/>.
/// </summary>
public sealed class RemoteUsageMeter : IUsageMeter
{
  private readonly IUsageCallerAccessor _caller;
  private readonly IRemoteUsageClient _client;
  private readonly RemoteUsageBuffer _buffer;
  private readonly IOptionsMonitor<UsageMeteringOptions> _options;
  private readonly ILogger<RemoteUsageMeter> _logger;

  public RemoteUsageMeter(
    IUsageCallerAccessor caller,
    IRemoteUsageClient client,
    RemoteUsageBuffer buffer,
    IOptionsMonitor<UsageMeteringOptions> options,
    ILogger<RemoteUsageMeter> logger)
  {
    _caller = caller;
    _client = client;
    _buffer = buffer;
    _options = options;
    _logger = logger;
  }

  /// <inheritdoc />
  public async Task<UsageCheckResult> CheckAsync(string bucket, CancellationToken cancellationToken = default)
  {
    var options = _options.CurrentValue;
    var caller = options.Enabled ? _caller.Current : null;
    if (caller == null) return Unknown(bucket, allowed: true);

    try
    {
      return options.IsBuffered(bucket)
        ? await _buffer.CheckAsync(caller, bucket, _client, cancellationToken)
        : await _client.CheckAsync(caller, bucket, cancellationToken);
    }
    catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
    {
      var open = options.DefaultFailMode == UsageFailMode.Open;
      _logger.LogWarning(error, "The usage allowance for bucket {Bucket} could not be checked, so the call is {Outcome}.", bucket, open ? "allowed" : "refused");
      return Unknown(bucket, allowed: open);
    }
  }

  /// <inheritdoc />
  public async Task RecordAsync(UsageRecord record, CancellationToken cancellationToken = default)
  {
    var options = _options.CurrentValue;
    var caller = options.Enabled ? _caller.Current : null;
    if (caller == null) return;

    if (options.IsBuffered(record.Bucket))
    {
      _buffer.Add(caller, record);
      return;
    }

    try
    {
      await _client.RecordAsync(caller, record, cancellationToken);
    }
    catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
    {
      // The work this usage was for has already been done; its result must still reach the caller.
      _logger.LogWarning(error, "Usage for bucket {Bucket} could not be recorded.", record.Bucket);
    }
  }

  /// <summary>Blocks on <see cref="CheckAsync"/>. Prefer the async method.</summary>
  public UsageCheckResult Check(string bucket) => CheckAsync(bucket).GetAwaiter().GetResult();

  /// <summary>Blocks on <see cref="RecordAsync"/>. Prefer the async method.</summary>
  public void Record(UsageRecord record) => RecordAsync(record).GetAwaiter().GetResult();

  private static UsageCheckResult Unknown(string bucket, bool allowed)
  {
    var now = DateTime.UtcNow;
    return new UsageCheckResult
    {
      Allowed = allowed,
      State = allowed ? UsageState.Ok : UsageState.Blocked,
      Bucket = bucket,
      Tier = string.Empty,
      Enforcement = allowed ? UsageEnforcementMode.Off : UsageEnforcementMode.Enforce,
      ResetAtUtc = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(1)
    };
  }
}
