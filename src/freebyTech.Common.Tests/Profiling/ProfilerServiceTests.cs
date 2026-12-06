using freebyTech.Common.ExtensionMethods;
using freebyTech.Common.Options;
using freebyTech.Common.Profiling;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace freebyTech.Common.Tests.Profiling
{
  public class ProfilerServiceTests
  {
    private const string On = "Enabled-Debug-Id";
    private const string Off = "Other-Debug-Id";

    private readonly FakeClock _clock = new FakeClock();
    private readonly CapturingLogger _logger = new CapturingLogger();
    private readonly MutableOptions _options = new MutableOptions(new ProfilerOptions { AppName = "testApp", DebugLoggingIDList = new List<string> { On } });

    private ProfilerService Profiler() => new ProfilerService(_options, _logger, _clock);

    [Fact]
    public void StopTimerReturnsElapsedMillisecondsAndLogsNothing()
    {
      var profiler = Profiler();

      profiler.StartTimer("work");
      _clock.Advance(125);

      Assert.Equal(125, profiler.StopTimer("work"));
      Assert.Empty(_logger.Lines);
    }

    [Fact]
    public void StopTimerReturnsZeroForATimerThatWasNeverStartedOrAlreadyStopped()
    {
      var profiler = Profiler();

      Assert.Equal(0, profiler.StopTimer("never started"));

      profiler.StartTimer("work");
      _clock.Advance(10);
      profiler.StopTimer("work");
      _clock.Advance(10);

      Assert.Equal(0, profiler.StopTimer("work"));
    }

    [Fact]
    public void StartTimerRestartsARunningTimer()
    {
      var profiler = Profiler();

      profiler.StartTimer("work");
      _clock.Advance(500);
      profiler.StartTimer("work");
      _clock.Advance(40);

      Assert.Equal(40, profiler.StopTimer("work"));
    }

    [Fact]
    public void TimersWithDifferentLabelsRunIndependently()
    {
      var profiler = Profiler();

      profiler.StartTimer("outer");
      _clock.Advance(100);
      profiler.StartTimer("inner");
      _clock.Advance(30);

      Assert.Equal(30, profiler.StopTimer("inner"));
      _clock.Advance(20);
      Assert.Equal(150, profiler.StopTimer("outer"));
    }

    [Fact]
    public void LogTimerLogsTheElapsedTimeForAnEnabledDebugId()
    {
      var profiler = Profiler();

      profiler.StartTimer("read budget");
      _clock.Advance(610);

      Assert.Equal(610, profiler.LogTimer(On, "read budget"));
      Assert.Equal(new[] { "Information: testApp\\Enabled-Debug-Id -> [Profiler] read budget took 610ms" }, _logger.Lines);
    }

    [Fact]
    public void LogTimerStopsTheTimerButLogsNothingForADebugIdThatIsNotEnabled()
    {
      var profiler = Profiler();

      profiler.StartTimer("work");
      _clock.Advance(75);

      Assert.Equal(75, profiler.LogTimer(Off, "work"));
      Assert.Empty(_logger.Lines);
      Assert.Equal(0, profiler.StopTimer("work"));
    }

    [Fact]
    public void LabelMomentLogsOnlyForAnEnabledDebugId()
    {
      var profiler = Profiler();

      profiler.LabelMoment(Off, "save");
      profiler.LabelMoment(On, "save");

      Assert.Equal(new[] { "Information: testApp\\Enabled-Debug-Id -> [Profiler] save starting..." }, _logger.Lines);
    }

    [Theory]
    [InlineData("Enabled-Debug-Id", true)]
    [InlineData("enabled-debug-id", true)]
    [InlineData("ENABLED-DEBUG-ID", true)]
    [InlineData("Other-Debug-Id", false)]
    [InlineData("Enabled-Debug", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void DebugIdsMatchWithoutRegardToCase(string? debugId, bool expected)
    {
      Assert.Equal(expected, Profiler().IsEnabled(debugId));
    }

    [Fact]
    public void NothingIsEnabledByDefault()
    {
      var profiler = new ProfilerService(new MutableOptions(new ProfilerOptions()), _logger, _clock);

      Assert.False(profiler.IsEnabled(On));
      Assert.False(profiler.IsEnabled(ProfilerOptions.AllDebugIds));
    }

    [Fact]
    public void AStarInTheListEnablesEveryDebugIdButNotAMissingOne()
    {
      _options.CurrentValue = new ProfilerOptions { DebugLoggingIDList = new List<string> { ProfilerOptions.AllDebugIds } };
      var profiler = Profiler();

      Assert.True(profiler.IsEnabled(Off));
      Assert.True(profiler.IsEnabled("anything"));
      Assert.False(profiler.IsEnabled(null));
      Assert.False(profiler.IsEnabled(""));
    }

    [Fact]
    public void ANullDebugIdListEnablesNothing()
    {
      _options.CurrentValue = new ProfilerOptions { DebugLoggingIDList = null! };

      Assert.False(Profiler().IsEnabled(On));
    }

    [Fact]
    public void AConfigurationChangeTakesEffectWithoutANewProfiler()
    {
      var profiler = Profiler();
      Assert.False(profiler.IsEnabled(Off));

      _options.CurrentValue = new ProfilerOptions { AppName = "renamed", DebugLoggingIDList = new List<string> { Off } };

      Assert.True(profiler.IsEnabled(Off));
      Assert.False(profiler.IsEnabled(On));
      profiler.LabelMoment(Off, "save");
      Assert.Equal(new[] { "Information: renamed\\Other-Debug-Id -> [Profiler] save starting..." }, _logger.Lines);
    }

    [Fact]
    public async Task MeasureAsyncReturnsTheResultAndLogsTheTime()
    {
      var profiler = Profiler();

      var result = await profiler.MeasureAsync(On, "apply tool", async () =>
      {
        await Task.Yield();
        _clock.Advance(240);
        return 42;
      });

      Assert.Equal(42, result);
      Assert.Equal(new[] { "Information: testApp\\Enabled-Debug-Id -> [Profiler] apply tool took 240ms" }, _logger.Lines);
    }

    [Fact]
    public async Task MeasureAsyncWithoutAResultLogsTheTime()
    {
      var profiler = Profiler();

      await profiler.MeasureAsync(On, "save", async () =>
      {
        await Task.Yield();
        _clock.Advance(350);
      });

      Assert.Equal(new[] { "Information: testApp\\Enabled-Debug-Id -> [Profiler] save took 350ms" }, _logger.Lines);
    }

    [Fact]
    public async Task MeasureAsyncLogsTheTimeAndRethrowsWhenTheWorkFails()
    {
      var profiler = Profiler();

      var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => profiler.MeasureAsync<int>(On, "save", () =>
      {
        _clock.Advance(15);
        throw new InvalidOperationException("save failed");
      }));

      Assert.Equal("save failed", thrown.Message);
      Assert.Equal(new[] { "Information: testApp\\Enabled-Debug-Id -> [Profiler] save took 15ms" }, _logger.Lines);
    }

    [Fact]
    public void MeasureRunsTheWorkReturnsItsResultAndLogsTheTime()
    {
      var profiler = Profiler();
      var ran = false;

      profiler.Measure(On, "map", () =>
      {
        ran = true;
        _clock.Advance(5);
      });
      var result = profiler.Measure(On, "sum", () =>
      {
        _clock.Advance(7);
        return "done";
      });

      Assert.True(ran);
      Assert.Equal("done", result);
      Assert.Equal(new[]
      {
        "Information: testApp\\Enabled-Debug-Id -> [Profiler] map took 5ms",
        "Information: testApp\\Enabled-Debug-Id -> [Profiler] sum took 7ms",
      }, _logger.Lines);
    }

    [Fact]
    public void MeasureLogsTheTimeAndRethrowsWhenTheWorkFails()
    {
      var profiler = Profiler();

      Assert.Throws<InvalidOperationException>(() => profiler.Measure(On, "map", () =>
      {
        _clock.Advance(3);
        throw new InvalidOperationException();
      }));

      Assert.Equal(new[] { "Information: testApp\\Enabled-Debug-Id -> [Profiler] map took 3ms" }, _logger.Lines);
    }

    [Fact]
    public void MeasureRunsTheWorkButLogsNothingForADebugIdThatIsNotEnabled()
    {
      var profiler = Profiler();

      Assert.Equal(9, profiler.Measure(Off, "sum", () => 9));
      Assert.Empty(_logger.Lines);
    }

    // Two reads with the same label started together must each report their own time.
    [Fact]
    public async Task MeasuresWithTheSameLabelDoNotDisturbEachOther()
    {
      var profiler = Profiler();
      var first = new TaskCompletionSource();
      var second = new TaskCompletionSource();

      var firstMeasure = profiler.MeasureAsync(On, "read", () => first.Task);
      _clock.Advance(100);
      var secondMeasure = profiler.MeasureAsync(On, "read", () => second.Task);
      _clock.Advance(50);
      second.SetResult();
      await secondMeasure;
      _clock.Advance(25);
      first.SetResult();
      await firstMeasure;

      Assert.Equal(new[]
      {
        "Information: testApp\\Enabled-Debug-Id -> [Profiler] read took 50ms",
        "Information: testApp\\Enabled-Debug-Id -> [Profiler] read took 175ms",
      }, _logger.Lines);
    }

    [Fact]
    public void MeasureDoesNotTouchANamedTimerWithTheSameLabel()
    {
      var profiler = Profiler();

      profiler.StartTimer("work");
      _clock.Advance(10);
      profiler.Measure(On, "work", () => _clock.Advance(20));
      _clock.Advance(5);

      Assert.Equal(35, profiler.StopTimer("work"));
    }

    [Fact]
    public void ElapsedTimeIsRoundedToTheNearestMillisecond()
    {
      var profiler = Profiler();

      profiler.StartTimer("work");
      _clock.AdvanceTicks(FakeClock.TicksPerMillisecond * 2 + FakeClock.TicksPerMillisecond * 6 / 10);

      Assert.Equal(3, profiler.StopTimer("work"));
    }

    [Fact]
    public void UsesTheSystemClockWhenNoneIsGiven()
    {
      var profiler = new ProfilerService(_options, _logger);

      profiler.StartTimer("work");

      Assert.InRange(profiler.StopTimer("work"), 0, 5000);
    }

    [Fact]
    public void AddProfilerServiceBindsTheSectionAndRegistersAScopedService()
    {
      var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
      {
        ["Profiler:AppName"] = "boundApp",
        ["Profiler:DebugLoggingIDList:0"] = "ToolCall",
        ["Profiler:DebugLoggingIDList:1"] = "BudgetEditor",
      }).Build();
      var services = new ServiceCollection();
      services.AddLogging();

      services.AddProfilerService(configuration.GetSection(ProfilerOptions.SectionName));

      using var provider = services.BuildServiceProvider();
      using var firstScope = provider.CreateScope();
      using var secondScope = provider.CreateScope();
      var profiler = firstScope.ServiceProvider.GetRequiredService<IProfilerService>();

      Assert.IsType<ProfilerService>(profiler);
      Assert.True(profiler.IsEnabled("toolcall"));
      Assert.True(profiler.IsEnabled("BudgetEditor"));
      Assert.False(profiler.IsEnabled("Other"));
      Assert.Equal("boundApp", provider.GetRequiredService<IOptions<ProfilerOptions>>().Value.AppName);
      Assert.Same(profiler, firstScope.ServiceProvider.GetRequiredService<IProfilerService>());
      Assert.NotSame(profiler, secondScope.ServiceProvider.GetRequiredService<IProfilerService>());
    }

    [Fact]
    public void AddProfilerServiceCanBeConfiguredInCodeAndKeepsAnEarlierRegistration()
    {
      var services = new ServiceCollection();
      services.AddLogging();
      services.AddScoped<IProfilerService, StubProfiler>();

      services.AddProfilerService(options => options.DebugLoggingIDList.Add("ToolCall"));

      using var provider = services.BuildServiceProvider();
      using var scope = provider.CreateScope();

      Assert.IsType<StubProfiler>(scope.ServiceProvider.GetRequiredService<IProfilerService>());
      Assert.Equal(new[] { "ToolCall" }, provider.GetRequiredService<IOptions<ProfilerOptions>>().Value.DebugLoggingIDList);
    }

    /// <summary>A clock the test moves by hand.</summary>
    private sealed class FakeClock : TimeProvider
    {
      public const long TicksPerMillisecond = 10_000;
      private long _ticks = 1_000_000;

      public override long TimestampFrequency => TicksPerMillisecond * 1000;

      public override long GetTimestamp() => Interlocked.Read(ref _ticks);

      public void Advance(long milliseconds) => AdvanceTicks(milliseconds * TicksPerMillisecond);

      public void AdvanceTicks(long ticks) => Interlocked.Add(ref _ticks, ticks);
    }

    private sealed class MutableOptions : IOptionsMonitor<ProfilerOptions>
    {
      public MutableOptions(ProfilerOptions value)
      {
        CurrentValue = value;
      }

      public ProfilerOptions CurrentValue { get; set; }

      public ProfilerOptions Get(string? name) => CurrentValue;

      public IDisposable? OnChange(Action<ProfilerOptions, string?> listener) => null;
    }

    private sealed class CapturingLogger : ILogger<ProfilerService>
    {
      public List<string> Lines { get; } = new List<string>();

      public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

      public bool IsEnabled(LogLevel logLevel) => true;

      public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
      {
        lock (Lines)
        {
          Lines.Add($"{logLevel}: {formatter(state, exception)}");
        }
      }
    }

    private sealed class StubProfiler : IProfilerService
    {
      public bool IsEnabled(string? debugId) => false;
      public void StartTimer(string label) { }
      public long StopTimer(string label) => 0;
      public void LabelMoment(string? debugId, string label) { }
      public long LogTimer(string? debugId, string label) => 0;
      public void Measure(string? debugId, string label, Action work) => work();
      public T Measure<T>(string? debugId, string label, Func<T> work) => work();
      public Task MeasureAsync(string? debugId, string label, Func<Task> work) => work();
      public Task<T> MeasureAsync<T>(string? debugId, string label, Func<Task<T>> work) => work();
    }
  }
}
