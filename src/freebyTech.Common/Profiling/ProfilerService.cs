using System.Collections.Concurrent;
using freebyTech.Common.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace freebyTech.Common.Profiling
{
  /// <summary>
  /// Times named pieces of work and logs the result for the debug IDs turned on in
  /// <see cref="ProfilerOptions"/>. The .NET counterpart of the ProfilerService in freeby-common-lib,
  /// with the same line format:
  /// <code>
  /// tivMcp.Api\ToolCall -> [Profiler] read budget took 610ms
  /// </code>
  /// Lines go to <see cref="ILogger"/> at Information level, so they reach the console (and any other
  /// sink) through the application's normal logging. The debug ID list is read on every call, so a
  /// configuration reload turns profiling on or off without a restart.
  /// </summary>
  /// <example>
  /// Register it:
  /// <code>
  /// services.AddProfilerService(Configuration.GetSection(ProfilerOptions.SectionName));
  /// </code>
  /// and use it:
  /// <code>
  /// var budget = await _profiler.MeasureAsync("BudgetEditor", "read budget", () => _api.GetJsonAsync(path));
  /// </code>
  /// </example>
  public class ProfilerService : IProfilerService
  {
    private readonly ConcurrentDictionary<string, long> _timers = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
    private readonly IOptionsMonitor<ProfilerOptions> _options;
    private readonly ILogger<ProfilerService> _logger;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Constructor. <paramref name="timeProvider"/> is for tests; the system clock is used when it is not given.
    /// </summary>
    public ProfilerService(IOptionsMonitor<ProfilerOptions> options, ILogger<ProfilerService> logger, TimeProvider? timeProvider = null)
    {
      _options = options;
      _logger = logger;
      _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public bool IsEnabled(string? debugId)
    {
      if (string.IsNullOrEmpty(debugId)) return false;

      var ids = _options.CurrentValue?.DebugLoggingIDList;
      if (ids == null) return false;

      foreach (var id in ids)
      {
        if (id == ProfilerOptions.AllDebugIds || string.Equals(id, debugId, StringComparison.OrdinalIgnoreCase)) return true;
      }
      return false;
    }

    /// <inheritdoc />
    public void StartTimer(string label)
    {
      _timers[label] = _timeProvider.GetTimestamp();
    }

    /// <inheritdoc />
    public long StopTimer(string label)
    {
      return _timers.TryRemove(label, out var started) ? ElapsedMs(started) : 0;
    }

    /// <inheritdoc />
    public void LabelMoment(string? debugId, string label)
    {
      if (!IsEnabled(debugId)) return;

      _logger.LogInformation("{AppName}\\{DebugId} -> [Profiler] {Label} starting...", AppName, debugId, label);
    }

    /// <inheritdoc />
    public long LogTimer(string? debugId, string label)
    {
      var elapsed = StopTimer(label);
      LogTook(debugId, label, elapsed);
      return elapsed;
    }

    /// <inheritdoc />
    public void Measure(string? debugId, string label, Action work)
    {
      var started = _timeProvider.GetTimestamp();
      try
      {
        work();
      }
      finally
      {
        LogTook(debugId, label, ElapsedMs(started));
      }
    }

    /// <inheritdoc />
    public T Measure<T>(string? debugId, string label, Func<T> work)
    {
      var started = _timeProvider.GetTimestamp();
      try
      {
        return work();
      }
      finally
      {
        LogTook(debugId, label, ElapsedMs(started));
      }
    }

    /// <inheritdoc />
    public async Task MeasureAsync(string? debugId, string label, Func<Task> work)
    {
      var started = _timeProvider.GetTimestamp();
      try
      {
        await work();
      }
      finally
      {
        LogTook(debugId, label, ElapsedMs(started));
      }
    }

    /// <inheritdoc />
    public async Task<T> MeasureAsync<T>(string? debugId, string label, Func<Task<T>> work)
    {
      var started = _timeProvider.GetTimestamp();
      try
      {
        return await work();
      }
      finally
      {
        LogTook(debugId, label, ElapsedMs(started));
      }
    }

    private string AppName => _options.CurrentValue?.AppName ?? string.Empty;

    private long ElapsedMs(long started)
    {
      return (long)Math.Round(_timeProvider.GetElapsedTime(started).TotalMilliseconds);
    }

    private void LogTook(string? debugId, string label, long elapsedMs)
    {
      if (!IsEnabled(debugId)) return;

      _logger.LogInformation("{AppName}\\{DebugId} -> [Profiler] {Label} took {ElapsedMs}ms", AppName, debugId, label, elapsedMs);
    }
  }
}
