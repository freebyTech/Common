using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace freebyTech.Common.Metering;

/// <summary>
/// DI + pipeline registration for the metering component. The host still MUST register the two identity
/// ports (<see cref="IPrivilegeChecker"/> and <see cref="ICurrentUserAccessor"/>) — there is no sensible
/// generic default — and typically replaces <see cref="IUsageStore"/> / <see cref="IUsageOverrideStore"/>
/// with durable adapters.
/// </summary>
public static class UsageMeteringRegistration
{
  /// <summary>Register the engine, binding options from the "UsageMetering" config section.</summary>
  public static IServiceCollection AddUsageMetering(this IServiceCollection services, IConfiguration configuration)
  {
    services.Configure<UsageMeteringOptions>(configuration.GetSection(UsageMeteringOptions.SectionName));
    return services.AddUsageMeteringCore();
  }

  /// <summary>Register the engine with options configured in code (handy for tests / non-config hosts).</summary>
  public static IServiceCollection AddUsageMetering(this IServiceCollection services, Action<UsageMeteringOptions> configure)
  {
    services.Configure(configure);
    return services.AddUsageMeteringCore();
  }

  private static IServiceCollection AddUsageMeteringCore(this IServiceCollection services)
  {
    // Defaults registered only if the host hasn't supplied its own (TryAdd*).
    // Registered through factories, here and for the two meters below, on purpose: a host uses
    // only one store, and has no reason to supply the ports the other one needs. A factory is
    // built when it is first asked for, so the unused half is never constructed and a host that
    // validates its services at startup (ValidateOnBuild) is not failed over it.
    services.TryAddScoped<IUsageContextResolver>(provider => ActivatorUtilities.CreateInstance<TierMappingContextResolver>(provider));
    services.TryAddSingleton<IUsageStore, InMemoryUsageStore>();
    services.TryAddSingleton<IUsageOverrideStore, NoOpUsageOverrideStore>();

    // Background sync: the in-memory counts and the service that syncs them. Idle unless a host
    // sets UsageMetering:SyncMode to Background.
    services.TryAddSingleton<UsageCounterBuffer>();
    services.TryAddSingleton<RemoteUsageBuffer>();
    services.AddHostedService<UsageSyncService>();

    // "Api" store: the counts live in another service, reached as the caller. Who the caller is
    // comes from an IUsageCallerAccessor the host registers (Common.Web has one for HTTP requests).
    services.AddHttpClient(HttpUsageClient.ClientName);
    services.TryAddSingleton<IRemoteUsageClient, HttpUsageClient>();

    // Which meter the app gets is configuration: UsageMetering:Store.
    services.TryAddScoped<IUsageMeter>(provider =>
      provider.GetRequiredService<IOptionsMonitor<UsageMeteringOptions>>().CurrentValue.UsesApiStore
        ? ActivatorUtilities.CreateInstance<RemoteUsageMeter>(provider)
        : ActivatorUtilities.CreateInstance<UsageService>(provider));
    return services;
  }
}
