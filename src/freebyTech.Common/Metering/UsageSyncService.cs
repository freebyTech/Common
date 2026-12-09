using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace freebyTech.Common.Metering;

/// <summary>
/// The background side of <see cref="UsageSyncMode.Background"/>: every
/// <see cref="UsageMeteringOptions.CounterFlushSeconds"/> it writes the usage recorded in memory and
/// reads the current counts back, so this process also sees what other pods and services counted.
/// It runs one last write when the host stops. It does nothing while no bucket is buffered.
/// </summary>
public sealed class UsageSyncService : BackgroundService
{
  private readonly IServiceScopeFactory _scopes;
  private readonly UsageCounterBuffer _counters;
  private readonly RemoteUsageBuffer _remote;
  private readonly IOptionsMonitor<UsageMeteringOptions> _options;
  private readonly ILogger<UsageSyncService> _logger;
  private readonly TimeProvider _time;

  public UsageSyncService(
    IServiceScopeFactory scopes,
    UsageCounterBuffer counters,
    RemoteUsageBuffer remote,
    IOptionsMonitor<UsageMeteringOptions> options,
    ILogger<UsageSyncService> logger,
    TimeProvider? timeProvider = null)
  {
    _scopes = scopes;
    _counters = counters;
    _remote = remote;
    _options = options;
    _logger = logger;
    _time = timeProvider ?? TimeProvider.System;
  }

  /// <summary>
  /// One sync pass over both buffers. Never throws: a failed pass leaves the usage in memory for the next.
  /// </summary>
  public async Task SyncOnceAsync(bool flushOnly = false, CancellationToken cancellationToken = default)
  {
    if (_counters.Count == 0 && _remote.Count == 0) return;

    try
    {
      var options = _options.CurrentValue;
      // The stores are usually scoped (a database context per scope), so each pass gets its own.
      using var scope = _scopes.CreateScope();

      if (_counters.Count > 0)
      {
        _counters.Sync(
          scope.ServiceProvider.GetRequiredService<IUsageStore>(),
          scope.ServiceProvider.GetRequiredService<IUsageOverrideStore>(),
          options,
          _logger,
          flushOnly);
      }

      if (_remote.Count > 0)
      {
        await _remote.SyncAsync(scope.ServiceProvider.GetRequiredService<IRemoteUsageClient>(), options, _logger, flushOnly, cancellationToken);
      }
    }
    catch (Exception error)
    {
      _logger.LogWarning(error, "A usage sync pass failed; it will be tried again.");
    }
  }

  /// <inheritdoc />
  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    while (!stoppingToken.IsCancellationRequested)
    {
      try
      {
        await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, _options.CurrentValue.CounterFlushSeconds)), _time, stoppingToken);
      }
      catch (OperationCanceledException)
      {
        break;
      }

      await SyncOnceAsync(cancellationToken: stoppingToken);
    }
  }

  /// <inheritdoc />
  public override async Task StopAsync(CancellationToken cancellationToken)
  {
    await base.StopAsync(cancellationToken);
    // Whatever was counted since the last pass is written before the process goes.
    await SyncOnceAsync(flushOnly: true, cancellationToken: cancellationToken);
  }
}
