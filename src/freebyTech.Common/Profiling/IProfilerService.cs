namespace freebyTech.Common.Profiling
{
  /// <summary>
  /// Times named pieces of work and writes the result to the log when the caller's debug ID is turned
  /// on in configuration (<see cref="freebyTech.Common.Options.ProfilerOptions.DebugLoggingIDList"/>).
  /// The .NET counterpart of the ProfilerService in freeby-common-lib.
  /// </summary>
  public interface IProfilerService
  {
    /// <summary>
    /// Whether timings for this debug ID are being logged. Use it to skip building an expensive label.
    /// </summary>
    bool IsEnabled(string? debugId);

    /// <summary>
    /// Starts (or restarts) the timer with this label.
    /// </summary>
    void StartTimer(string label);

    /// <summary>
    /// Stops the timer with this label and returns the elapsed milliseconds, or 0 when no such timer
    /// is running. Logs nothing.
    /// </summary>
    long StopTimer(string label);

    /// <summary>
    /// Logs that the labelled work is starting, when the debug ID is turned on.
    /// </summary>
    void LabelMoment(string? debugId, string label);

    /// <summary>
    /// Stops the timer with this label and, when the debug ID is turned on, logs how long it took.
    /// Returns the elapsed milliseconds, or 0 when no such timer was running.
    /// </summary>
    long LogTimer(string? debugId, string label);

    /// <summary>
    /// Runs the work and logs how long it took, also when it throws. Safe to run several at once
    /// with the same label.
    /// </summary>
    void Measure(string? debugId, string label, Action work);

    /// <summary>
    /// Runs the work and logs how long it took, also when it throws. Safe to run several at once
    /// with the same label.
    /// </summary>
    T Measure<T>(string? debugId, string label, Func<T> work);

    /// <summary>
    /// Awaits the work and logs how long it took, also when it throws. Safe to run several at once
    /// with the same label.
    /// </summary>
    Task MeasureAsync(string? debugId, string label, Func<Task> work);

    /// <summary>
    /// Awaits the work and logs how long it took, also when it throws. Safe to run several at once
    /// with the same label.
    /// </summary>
    Task<T> MeasureAsync<T>(string? debugId, string label, Func<Task<T>> work);
  }
}
