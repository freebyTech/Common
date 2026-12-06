namespace freebyTech.Common.Options
{
  /// <summary>
  /// Configuration for <see cref="freebyTech.Common.Profiling.ProfilerService"/>: the application name
  /// that prefixes each line, and the debug IDs whose timings are written to the log.
  /// </summary>
  /// <example>
  /// appsettings.json:
  /// <code>
  /// "Profiler": { "AppName": "tivMcp.Api", "DebugLoggingIDList": [ "ToolCall", "BudgetEditor" ] }
  /// </code>
  /// or environment variables: <c>Profiler__DebugLoggingIDList__0=ToolCall</c>.
  /// Registered with <c>services.AddProfilerService(Configuration.GetSection("Profiler"))</c>.
  /// </example>
  public class ProfilerOptions
  {
    /// <summary>
    /// The configuration section name used by convention.
    /// </summary>
    public const string SectionName = "Profiler";

    /// <summary>
    /// A debug ID that turns on every debug ID when it is in <see cref="DebugLoggingIDList"/>.
    /// </summary>
    public const string AllDebugIds = "*";

    /// <summary>
    /// Prefixes each profiler line, so lines from several applications can be told apart.
    /// </summary>
    public string AppName { get; set; } = string.Empty;

    /// <summary>
    /// The debug IDs whose timings are logged. Compared without regard to case. Empty (the default)
    /// means nothing is logged; "*" means everything is.
    /// </summary>
    public List<string> DebugLoggingIDList { get; set; } = new List<string>();
  }
}
