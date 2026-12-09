using System.Net;
using System.Text;
using freebyTech.Common.Metering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using ManualTime = freebyTech.Common.Tests.Metering.BackgroundSyncSqlTests.ManualTime;

namespace freebyTech.Common.Tests.Metering;

/// <summary>
/// The "Api" store: the counts live in another service, reached as the signed-in user. In the
/// foreground every check and record is a request; in the background they work on memory and a sync
/// pass posts the increments and reads the allowance back.
/// </summary>
public class BackgroundSyncApiTests
{
  private static readonly UsageCaller Ann = new("auth0|ann", "ann-token-1");

  /// <summary>Stands in for the service that keeps the counts: one limit, a count per caller.</summary>
  private sealed class FakeUsageService : IRemoteUsageClient
  {
    private readonly Dictionary<string, long> _calls = new();
    public long Limit = 3;
    public UsageEnforcementMode Enforcement = UsageEnforcementMode.Enforce;
    public DateTime ResetAtUtc = new(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    public bool Fail;
    public List<string> Requests { get; } = new();

    public long Counted(string key) => _calls.GetValueOrDefault(key);
    public void CountedElsewhere(string key, long calls) => _calls[key] = Counted(key) + calls;

    public Task<UsageCheckResult> CheckAsync(UsageCaller caller, string bucket, CancellationToken cancellationToken = default)
    {
      lock (Requests) Requests.Add($"check {bucket} as {caller.BearerToken}");
      if (Fail) throw new HttpRequestException("usage service is down");
      lock (_calls) return Task.FromResult(Result(caller, bucket));
    }

    public Task<UsageCheckResult> RecordAsync(UsageCaller caller, UsageRecord record, CancellationToken cancellationToken = default)
    {
      lock (Requests) Requests.Add($"record {record.Calls} {record.Bucket} as {caller.BearerToken}");
      if (Fail) throw new HttpRequestException("usage service is down");
      lock (_calls)
      {
        _calls[caller.Key] = Counted(caller.Key) + record.Calls;
        return Task.FromResult(Result(caller, record.Bucket));
      }
    }

    private UsageCheckResult Result(UsageCaller caller, string bucket)
    {
      var used = Counted(caller.Key);
      var blocked = used >= Limit && Enforcement == UsageEnforcementMode.Enforce;
      return new UsageCheckResult
      {
        Allowed = !blocked,
        State = blocked ? UsageState.Blocked : UsageState.Ok,
        Bucket = bucket,
        Tier = "free",
        Enforcement = Enforcement,
        ResetAtUtc = ResetAtUtc,
        Dimensions = new[] { new DimensionUsage("calls", used, Limit, UsageDecider.Percent(used, Limit), UsageState.Ok) }
      };
    }
  }

  private sealed class FixedCaller : IUsageCallerAccessor
  {
    public UsageCaller? Current { get; set; } = Ann;
  }

  private sealed class Rig
  {
    public ManualTime Time { get; } = new();
    public FakeUsageService Service { get; } = new();
    public FixedCaller Caller { get; } = new();
    public UsageMeteringOptions Options { get; } = new() { Store = UsageMeteringOptions.ApiStore, SyncMode = UsageSyncMode.Background, ForegroundBuckets = { "agent" } };
    public RemoteUsageBuffer Buffer { get; }
    public RemoteUsageMeter Meter { get; }

    public Rig()
    {
      Buffer = new RemoteUsageBuffer(Time);
      Meter = new RemoteUsageMeter(Caller, Service, Buffer, new BackgroundSyncSqlTests.StaticOptions<UsageMeteringOptions>(Options), NullLogger<RemoteUsageMeter>.Instance);
    }

    public Task<int> Sync(bool flushOnly = false) => Buffer.SyncAsync(Service, Options, NullLogger.Instance, flushOnly);
  }

  [Fact]
  public async Task Only_the_first_call_for_a_user_makes_a_request()
  {
    var rig = new Rig { Service = { Limit = 100 } };

    for (var i = 0; i < 10; i++)
    {
      Assert.True((await rig.Meter.CheckAsync("mcp-tool")).Allowed);
      await rig.Meter.RecordAsync(new UsageRecord("mcp-tool"));
    }

    Assert.Equal(new[] { "check mcp-tool as ann-token-1" }, rig.Service.Requests);
    Assert.Equal(0, rig.Service.Counted(Ann.Key));
  }

  [Fact]
  public async Task Usage_recorded_in_memory_counts_against_the_limit_at_once()
  {
    var rig = new Rig { Service = { Limit = 2 } };

    await rig.Meter.CheckAsync("mcp-tool");
    await rig.Meter.RecordAsync(new UsageRecord("mcp-tool"));
    Assert.True((await rig.Meter.CheckAsync("mcp-tool")).Allowed);
    await rig.Meter.RecordAsync(new UsageRecord("mcp-tool"));

    var check = await rig.Meter.CheckAsync("mcp-tool");
    Assert.False(check.Allowed);
    Assert.Equal(UsageState.Blocked, check.State);
    Assert.Equal("free", check.Tier);
    Assert.Equal(2, check.Dimensions.Single().Used);
    Assert.Single(rig.Service.Requests);
  }

  [Fact]
  public async Task A_sync_posts_the_whole_increment_in_one_request_with_the_latest_token()
  {
    var rig = new Rig { Service = { Limit = 100 } };
    await rig.Meter.CheckAsync("mcp-tool");
    await rig.Meter.RecordAsync(new UsageRecord("mcp-tool"));
    rig.Caller.Current = Ann with { BearerToken = "ann-token-2" };
    await rig.Meter.RecordAsync(new UsageRecord("mcp-tool"));
    await rig.Meter.RecordAsync(new UsageRecord("mcp-tool"));

    Assert.Equal(1, await rig.Sync());

    Assert.Equal(3, rig.Service.Counted(Ann.Key));
    Assert.Equal("record 3 mcp-tool as ann-token-2", rig.Service.Requests.Last());
    Assert.Equal(2, rig.Service.Requests.Count);
    Assert.Equal(3, (await rig.Meter.CheckAsync("mcp-tool")).Dimensions.Single().Used);
  }

  [Fact]
  public async Task Usage_counted_elsewhere_is_seen_after_the_next_sync_and_then_denies()
  {
    var rig = new Rig { Service = { Limit = 3 } };
    Assert.True((await rig.Meter.CheckAsync("mcp-tool")).Allowed);

    rig.Service.CountedElsewhere(Ann.Key, 3);
    Assert.True((await rig.Meter.CheckAsync("mcp-tool")).Allowed);
    await rig.Meter.RecordAsync(new UsageRecord("mcp-tool"));

    await rig.Sync();

    Assert.Equal(4, rig.Service.Counted(Ann.Key));
    Assert.False((await rig.Meter.CheckAsync("mcp-tool")).Allowed);
  }

  [Fact]
  public async Task An_active_user_is_read_back_and_an_idle_one_costs_no_requests()
  {
    var rig = new Rig { Service = { Limit = 100 } };
    await rig.Meter.CheckAsync("mcp-tool");
    rig.Service.CountedElsewhere(Ann.Key, 7);

    await rig.Sync();
    Assert.Single(rig.Service.Requests);

    rig.Time.Advance(6);
    await rig.Sync();
    Assert.Equal(2, rig.Service.Requests.Count);

    for (var i = 0; i < 5; i++)
    {
      rig.Time.Advance(6);
      await rig.Sync();
    }
    Assert.Equal(2, rig.Service.Requests.Count);
    Assert.Equal(7, (await rig.Meter.CheckAsync("mcp-tool")).Dimensions.Single().Used);
    Assert.Equal(2, rig.Service.Requests.Count);
  }

  [Fact]
  public async Task A_failed_post_is_retried_without_counting_twice()
  {
    var rig = new Rig { Service = { Limit = 100 } };
    await rig.Meter.CheckAsync("mcp-tool");
    await rig.Meter.RecordAsync(new UsageRecord("mcp-tool"));
    await rig.Meter.RecordAsync(new UsageRecord("mcp-tool"));

    rig.Service.Fail = true;
    Assert.Equal(0, await rig.Sync());
    Assert.Equal(2, (await rig.Meter.CheckAsync("mcp-tool")).Dimensions.Single().Used);

    rig.Service.Fail = false;
    Assert.Equal(1, await rig.Sync());
    Assert.Equal(2, rig.Service.Counted(Ann.Key));
    Assert.Equal(2, (await rig.Meter.CheckAsync("mcp-tool")).Dimensions.Single().Used);
  }

  [Fact]
  public async Task After_three_failed_syncs_an_entry_waits_for_the_users_next_call()
  {
    var rig = new Rig { Service = { Limit = 100 } };
    await rig.Meter.CheckAsync("mcp-tool");
    await rig.Meter.RecordAsync(new UsageRecord("mcp-tool"));

    rig.Service.Fail = true;
    for (var i = 0; i < 6; i++) await rig.Sync();
    Assert.Equal(3, rig.Service.Requests.Count(request => request.StartsWith("record", StringComparison.Ordinal)));

    // The user comes back with a fresh token and the waiting usage goes with the new call's.
    rig.Service.Fail = false;
    rig.Caller.Current = Ann with { BearerToken = "ann-token-2" };
    await rig.Meter.RecordAsync(new UsageRecord("mcp-tool"));
    Assert.Equal(1, await rig.Sync());

    Assert.Equal(2, rig.Service.Counted(Ann.Key));
    Assert.Equal("record 2 mcp-tool as ann-token-2", rig.Service.Requests.Last());
  }

  [Fact]
  public async Task An_idle_entry_is_dropped_after_the_idle_time()
  {
    var rig = new Rig { Service = { Limit = 100 } };
    await rig.Meter.CheckAsync("mcp-tool");
    rig.Time.Advance(6);
    await rig.Sync();

    rig.Time.Advance(3590);
    await rig.Sync();
    Assert.Equal(1, rig.Buffer.Count);

    rig.Time.Advance(20);
    await rig.Sync();
    Assert.Equal(0, rig.Buffer.Count);
  }

  [Fact]
  public async Task The_first_check_after_the_month_turns_asks_again()
  {
    var rig = new Rig { Service = { Limit = 100, ResetAtUtc = new DateTime(2026, 12, 8, 12, 0, 30, DateTimeKind.Utc) } };
    await rig.Meter.CheckAsync("mcp-tool");
    await rig.Meter.CheckAsync("mcp-tool");
    Assert.Single(rig.Service.Requests);

    rig.Time.Advance(31);
    rig.Service.ResetAtUtc = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    await rig.Meter.CheckAsync("mcp-tool");
    await rig.Meter.CheckAsync("mcp-tool");

    Assert.Equal(2, rig.Service.Requests.Count);
  }

  [Fact]
  public async Task A_foreground_bucket_makes_a_request_for_every_check_and_record()
  {
    var rig = new Rig { Service = { Limit = 100 } };

    await rig.Meter.CheckAsync("agent");
    await rig.Meter.RecordAsync(new UsageRecord("agent", Tokens: 1200));
    await rig.Meter.CheckAsync("agent");

    Assert.Equal(new[] { "check agent as ann-token-1", "record 1 agent as ann-token-1", "check agent as ann-token-1" }, rig.Service.Requests);
    Assert.Equal(0, rig.Buffer.Count);
  }

  [Fact]
  public async Task Nobody_signed_in_is_allowed_and_nothing_is_counted()
  {
    var rig = new Rig { Caller = { Current = null } };

    Assert.True((await rig.Meter.CheckAsync("mcp-tool")).Allowed);
    await rig.Meter.RecordAsync(new UsageRecord("mcp-tool"));

    Assert.Empty(rig.Service.Requests);
    Assert.Equal(0, rig.Buffer.Count);
  }

  [Theory]
  [InlineData(UsageFailMode.Open, true)]
  [InlineData(UsageFailMode.Closed, false)]
  public async Task When_the_usage_service_cannot_be_reached_the_fail_mode_decides(UsageFailMode failMode, bool allowed)
  {
    var rig = new Rig { Service = { Fail = true } };
    rig.Options.DefaultFailMode = failMode;

    Assert.Equal(allowed, (await rig.Meter.CheckAsync("mcp-tool")).Allowed);
    Assert.Equal(allowed, (await rig.Meter.CheckAsync("agent")).Allowed);
    // Recording never throws: the work it reports has already been done.
    await rig.Meter.RecordAsync(new UsageRecord("agent"));
  }

  [Fact]
  public void The_synchronous_methods_work_too()
  {
    var rig = new Rig { Service = { Limit = 1 } };

    Assert.True(rig.Meter.Check("mcp-tool").Allowed);
    rig.Meter.Record(new UsageRecord("mcp-tool"));
    Assert.False(rig.Meter.Check("mcp-tool").Allowed);
  }

  [Fact]
  public void Extra_usage_is_only_applied_to_dimensions_that_have_a_limit_and_monitor_never_blocks()
  {
    var last = new UsageCheckResult
    {
      Allowed = true,
      State = UsageState.Ok,
      Bucket = "agent",
      Tier = "paid",
      Enforcement = UsageEnforcementMode.Monitor,
      ResetAtUtc = DateTime.UtcNow.AddDays(1),
      Dimensions = new[] { new DimensionUsage("calls", 1, 2, 50, UsageState.Ok), new DimensionUsage("tokens", 10, 1000, 1, UsageState.Ok) }
    };

    var result = RemoteUsageBuffer.Apply(last, new BucketCounters(Calls: 5, Tokens: 90, CostCents: 3));

    Assert.True(result.Allowed);
    Assert.Equal(UsageState.Critical, result.State);
    Assert.Equal(6, result.Dimensions[0].Used);
    Assert.Equal(300, result.Dimensions[0].Percent);
    Assert.Equal(100, result.Dimensions[1].Used);
    Assert.Equal(UsageState.Ok, result.Dimensions[1].State);
    Assert.Same(last, RemoteUsageBuffer.Apply(last, BucketCounters.Zero));
  }

  private sealed class RecordingHandler : HttpMessageHandler
  {
    public List<(HttpMethod Method, string Url, string? Authorization, string Body)> Requests { get; } = new();
    public string Answer = """{"allowed":false,"state":"Blocked","bucket":"mcp-tool","tier":"free","enforcement":2,"resetAtUtc":"2027-01-01T00:00:00Z","dimensions":[{"name":"calls","used":50,"limit":50,"percent":100,"state":"Critical"}]}""";
    public HttpStatusCode Status = HttpStatusCode.OK;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
      var body = request.Content == null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
      Requests.Add((request.Method, request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(), body));
      return new HttpResponseMessage(Status) { Content = new StringContent(Answer, Encoding.UTF8, "application/json") };
    }
  }

  private static (ServiceProvider Provider, RecordingHandler Handler) Host(Action<UsageMeteringOptions>? configure = null)
  {
    var handler = new RecordingHandler();
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddUsageMetering(options =>
    {
      options.Store = "api";
      options.Api.BaseUrl = "https://api.example.test/tiv/";
      configure?.Invoke(options);
    });
    services.AddSingleton<IUsageCallerAccessor>(new FixedCaller());
    services.AddHttpClient(HttpUsageClient.ClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
    return (services.BuildServiceProvider(), handler);
  }

  [Fact]
  public async Task The_built_in_client_calls_the_usage_endpoints_as_the_caller_and_reads_the_answer()
  {
    var (provider, handler) = Host();
    await using var _ = provider;
    var client = provider.GetRequiredService<IRemoteUsageClient>();

    var check = await client.CheckAsync(Ann, "mcp tool");
    await client.RecordAsync(Ann, new UsageRecord("mcp-tool", Calls: 4, Tokens: 9));

    Assert.False(check.Allowed);
    Assert.Equal(UsageState.Blocked, check.State);
    Assert.Equal(UsageEnforcementMode.Enforce, check.Enforcement);
    Assert.Equal(50, check.Dimensions.Single().Limit);

    Assert.Equal((HttpMethod.Get, "https://api.example.test/tiv/usage/check?bucket=mcp%20tool", "Bearer ann-token-1"), (handler.Requests[0].Method, handler.Requests[0].Url, handler.Requests[0].Authorization));
    Assert.Equal((HttpMethod.Post, "https://api.example.test/tiv/usage/record", "Bearer ann-token-1"), (handler.Requests[1].Method, handler.Requests[1].Url, handler.Requests[1].Authorization));
    Assert.Equal("""{"bucket":"mcp-tool","calls":4,"tokens":9,"costCents":0}""", handler.Requests[1].Body);
  }

  [Fact]
  public async Task The_built_in_client_throws_when_the_service_refuses_or_no_address_is_set()
  {
    var (provider, handler) = Host();
    await using var _ = provider;
    handler.Status = HttpStatusCode.Unauthorized;
    await Assert.ThrowsAsync<HttpRequestException>(() => provider.GetRequiredService<IRemoteUsageClient>().CheckAsync(Ann, "mcp-tool"));

    var (unset, _) = Host(options => options.Api.BaseUrl = "");
    await using var __ = unset;
    await Assert.ThrowsAsync<InvalidOperationException>(() => unset.GetRequiredService<IRemoteUsageClient>().CheckAsync(Ann, "mcp-tool"));
  }

  [Fact]
  public async Task With_the_api_store_configured_the_app_gets_the_remote_meter_and_the_background_service_posts_for_it()
  {
    var (provider, handler) = Host(options => options.SyncMode = UsageSyncMode.Background);
    await using var _ = provider;
    handler.Answer = handler.Answer.Replace("\"allowed\":false,\"state\":\"Blocked\"", "\"allowed\":true,\"state\":\"Ok\"").Replace("\"used\":50", "\"used\":1");
    var caller = (FixedCaller)provider.GetRequiredService<IUsageCallerAccessor>();

    using (var scope = provider.CreateScope())
    {
      var meter = scope.ServiceProvider.GetRequiredService<IUsageMeter>();
      Assert.IsType<RemoteUsageMeter>(meter);

      Assert.True((await meter.CheckAsync("mcp-tool")).Allowed);
      await meter.RecordAsync(new UsageRecord("mcp-tool"));
      await meter.CheckAsync("mcp-tool");
    }
    Assert.Equal("Bearer ann-token-1", Assert.Single(handler.Requests).Authorization);

    // The background service posts it after the request has ended, when nobody is the current caller.
    caller.Current = null;
    var sync = provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>().OfType<UsageSyncService>().Single();
    await sync.SyncOnceAsync();

    Assert.Equal(2, handler.Requests.Count);
    Assert.Equal(HttpMethod.Post, handler.Requests[1].Method);
    Assert.Equal("Bearer ann-token-1", handler.Requests[1].Authorization);
  }

  // A host that validates its services at startup (ASP.NET Core does in Development) must start
  // when it supplies only what its own store needs. Both hosts failed to start on this once.
  private static readonly ServiceProviderOptions Strict = new() { ValidateOnBuild = true, ValidateScopes = true };

  private sealed class SignedInUser : ICurrentUserAccessor
  {
    public bool IsAuthenticated => true;
    public Guid UserId { get; } = Guid.NewGuid();
  }

  private sealed class NoPrivileges : IPrivilegeChecker
  {
    public bool Has(string privilege) => false;
  }

  [Fact]
  public async Task A_host_of_the_api_store_starts_under_strict_validation_without_the_sql_stores_identity_ports()
  {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddScoped<IUsageCallerAccessor, FixedCaller>();
    services.AddScoped<IRemoteUsageClient, FakeUsageService>();
    services.AddUsageMetering(options =>
    {
      options.Store = UsageMeteringOptions.ApiStore;
      options.SyncMode = UsageSyncMode.Background;
    });

    await using var provider = services.BuildServiceProvider(Strict);
    using var scope = provider.CreateScope();

    Assert.IsType<RemoteUsageMeter>(scope.ServiceProvider.GetRequiredService<IUsageMeter>());
    Assert.Single(provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>().OfType<UsageSyncService>());
  }

  [Fact]
  public async Task A_host_of_the_sql_store_starts_under_strict_validation_without_a_caller_accessor()
  {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddScoped<ICurrentUserAccessor, SignedInUser>();
    services.AddScoped<IPrivilegeChecker, NoPrivileges>();
    services.AddScoped<IUsageStore, InMemoryUsageStore>();
    services.AddUsageMetering(options => options.SyncMode = UsageSyncMode.Background);

    await using var provider = services.BuildServiceProvider(Strict);
    using var scope = provider.CreateScope();

    Assert.IsType<UsageService>(scope.ServiceProvider.GetRequiredService<IUsageMeter>());
    Assert.True((await scope.ServiceProvider.GetRequiredService<IUsageMeter>().CheckAsync("anything")).Allowed);
  }

  [Fact]
  public async Task Without_a_caller_accessor_the_api_store_says_what_is_missing()
  {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddUsageMetering(options => options.Store = UsageMeteringOptions.ApiStore);
    await using var provider = services.BuildServiceProvider();
    using var scope = provider.CreateScope();

    var error = Assert.Throws<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<IUsageMeter>());
    Assert.Contains(nameof(IUsageCallerAccessor), error.Message);
  }
}
