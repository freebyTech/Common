# Common

Common Library for freebyTech Software written in .NET 10.0. Because it is written in .NET 10.0, this library can be run on Windows, Linux, or a Mac.

Technologies currently used are:

- .NET 10.0

## Installing Required Tools

| Tool                               | URL                                            |
| ---------------------------------- | ---------------------------------------------- |
| Git for Windows                    | https://git-scm.com/download/win               |
| Install Latest .NET 10.0 SDK       | https://www.microsoft.com/net/download/windows |
| Install Latest LTS Version of Node | https://nodejs.org/en/                         |
| GitHub Command Line                | https://cli.github.com/                        |

# Building this project

```
# Building the library
cd ./src/freebyTech.Common
dotnet build

# Building and running unit tests
cd ./src/freebyTech.Common.Tests
dotnet test

# Build via the docker build file
docker build ./src -t freebyTech/common
```

# Pulling this package from NuGet

The standard released version of this package can be referenced in a project by pulling it from NuGet.

```
# VS Code or command line usage
dotnet add package freebyTech.Common

# Visual Studio Package Manager Console
install-package freebyTech.Common
```

# Usage Metering & Quotas

> The engine lives here in **freebyTech.Common** (namespace `freebyTech.Common.Metering`) so that any host can
> use it, web or command line. The two pieces that need ASP.NET Core — the request middleware
> (`UseUsageMetering()`) and the caller accessor that reads the current HTTP request — are in
> **freebyTech.Common.Web** (namespace `freebyTech.Common.Web.Metering`).

A drop-in component for **per-user API usage metering and quota enforcement**. One set of counters drives
four things at once:

1. **Quota limiting** — block a user once they exceed their monthly allowance.
2. **Usage analytics** — how many calls / tokens / cost each user has consumed this period.
3. **The 402 decision** — the component decides *allow vs. deny* and supplies the reset time.
4. **A user-facing usage meter** — `Check` returns the used / limit / percent / state per dimension.

It is **generic**: it knows nothing about your user model, your privilege names, or your database. It works
in terms of **opaque tier strings** and a small set of **ports** your application implements. Tiers are
**data-driven** — you add `free` / `paid` / `pro` / `enterprise` / `beta-tester` / … purely in config, with
no code change.

## Mental model — ports & adapters

```
                     freebyTech.Common      (this library — generic)
   ┌───────────────────────────────────────────────────────────────────────┐
   │  IUsageMeter  ── UsageService (engine) ── UsageDecider (pure decisions) │
   │        │                                                                │
   │        ├── IUsageContextResolver  ← TierMappingContextResolver (default)│
   │        ├── IUsageStore            ← InMemoryUsageStore       (default)  │
   │        └── IUsageOverrideStore    ← NoOpUsageOverrideStore   (default)  │
   └──────────────▲───────────────▲──────────────────▲──────────────────────┘
                  │ implements     │ implements        │ replaces defaults
   ┌──────────────┴───────────────┴──────────────────┴──────────────────────┐
   │  YOUR APP (the adapters)                                                │
   │   • IPrivilegeChecker   — "does the caller hold privilege X?"  (REQUIRED)│
   │   • ICurrentUserAccessor — the caller's id + authenticated?    (REQUIRED)│
   │   • IUsageStore / IUsageOverrideStore — durable persistence    (optional)│
   └───────────────────────────────────────────────────────────────────────┘
```

The dependency only ever runs **your app → this library**. The library never references your domain types.

## Core concepts

| Concept | Meaning |
| --- | --- |
| **Bucket** | A category of usage you meter and limit, e.g. `agent`, `report`, `bulk-save`, `other`. You choose the names. |
| **Tier** | An opaque string (`free`, `paid`, `admin`, …) that selects a set of limits. Resolved from the caller's privileges via config. |
| **Dimension** | What a bucket counts: `calls`, `tokens`, `costCents`. A limit may be set on any subset; exceeding **any** set dimension trips the quota. |
| **Enforcement mode** | `Off` (not metered), `Monitor` (counted + evaluated, never blocked — logs would-be-blocks), `Enforce` (blocks at 100%). |
| **State** | `Ok` → `Approaching` (≥ warn %) → `Critical` (≥ critical %, or ≥100% while only monitoring) → `Blocked` (≥100% and enforcing). |
| **Reset** | Calendar month in **UTC** (00:00 UTC on the 1st). |
| **Fail mode** | If the store is unavailable: `Open` (allow — never block real work) or `Closed` (deny — cost-safe, used for `agent`). |

## Component reference

**Provided by the library:**

| Type | What it is |
| --- | --- |
| `IUsageMeter` | The facade your code calls: `Check(bucket)` before serving, `Record(usageRecord)` after. |
| `UsageService` | The engine implementing `IUsageMeter`. Composes the resolver, stores, and options. No domain knowledge. |
| `UsageDecider` | **Pure, static** decision logic (tier resolution, limit resolution, percent/state math, over-limit test). Side-effect-free and independently unit-testable. |
| `IUsageContextResolver` / `TierMappingContextResolver` | Resolves the caller's `UsageContext` (id + tier). The default walks `TierMappings` via `IPrivilegeChecker`. |
| `IUsageStore` / `InMemoryUsageStore` | Reads + increments the period counters. The in-memory default is self-testable and a dev fallback; replace it with a durable adapter in production. |
| `IUsageOverrideStore` / `NoOpUsageOverrideStore` | Per-user limit overrides (comps, credits, throttling). Default returns none. |
| `UsageBucketAttribute` | `[UsageBucket("agent")]` — tags a controller/action with its bucket. Plain attribute (works on MVC and minimal APIs). |
| `UsageMeteringMiddleware` / `UseUsageMetering()` (in **freebyTech.Common.Web**, namespace `freebyTech.Common.Web.Metering`) | Reads the bucket off endpoint metadata, checks before the endpoint (→ `402` when enforced + exhausted), records one call after. |
| `AddUsageMetering(...)` | DI registration (binds options, registers engine + defaults). |
| `UsageMeteringOptions` (+ `TierMappingOption`, `TierOption`, `BucketLimitOption`) | The full config surface. |
| `UsageContext`, `UsageRecord`, `BucketCounters`, `BucketLimits`, `UsageCheckResult`, `DimensionUsage` | The data types passed around. |

**You must provide (no sensible generic default exists):**

| Port | Responsibility |
| --- | --- |
| `IPrivilegeChecker` | `bool Has(string privilege)` — does the current caller hold this privilege? |
| `ICurrentUserAccessor` | `bool IsAuthenticated` + `Guid UserId` — the current caller. |

**You should provide in production** (the in-memory/no-op defaults are for dev + tests):

| Port | Responsibility |
| --- | --- |
| `IUsageStore` | Durable, shared counters (SQL/Redis). |
| `IUsageOverrideStore` | Per-user override lookups. |

## Wiring it up

**1. Implement the two required ports.** Both typically wrap the same per-request user, so resolve it once:

```csharp
using freebyTech.Common.Metering;

// A scoped holder resolved once per request (populate from your auth pipeline).
public sealed class CurrentUser
{
    public bool IsAuthenticated { get; set; }
    public Guid Id { get; set; }
    public HashSet<string> Privileges { get; set; } = new();
}

public sealed class AppCurrentUserAccessor : ICurrentUserAccessor
{
    private readonly CurrentUser _u;
    public AppCurrentUserAccessor(CurrentUser u) => _u = u;
    public bool IsAuthenticated => _u.IsAuthenticated;
    public Guid UserId => _u.Id;
}

public sealed class AppPrivilegeChecker : IPrivilegeChecker
{
    private readonly CurrentUser _u;
    public AppPrivilegeChecker(CurrentUser u) => _u = u;
    public bool Has(string privilege) => _u.Privileges.Contains(privilege);
}
```

> **Tip:** resolve your user entity once per request (e.g. in middleware or a scoped service) and have both
> adapters read from it — don't re-hit the database inside `Has()`, which is called during every `Check`.

**2. Register the component and your adapters:**

```csharp
using freebyTech.Common.Metering;

builder.Services.AddScoped<CurrentUser>();                       // your per-request user holder
builder.Services.AddScoped<ICurrentUserAccessor, AppCurrentUserAccessor>();
builder.Services.AddScoped<IPrivilegeChecker, AppPrivilegeChecker>();

// Binds options from the "UsageMetering" config section and registers the engine + defaults.
builder.Services.AddUsageMetering(builder.Configuration);

// In production, replace the in-memory store with your durable adapter:
// builder.Services.AddSingleton<IUsageStore, SqlUsageStore>();
// builder.Services.AddScoped<IUsageOverrideStore, SqlUsageOverrideStore>();
```

**3. Add the middleware** (after authentication, so the caller is known):

```csharp
app.UseAuthentication();
app.UseUsageMetering();   // checks + records any endpoint tagged with [UsageBucket]
```

**4. Tag the endpoints you want metered:**

```csharp
[ApiController]
[Route("agent")]
[UsageBucket("agent")]                 // whole controller counts against the "agent" bucket
public class AgentController : ControllerBase
{
    [HttpPost("transform")]
    public IActionResult Transform(...) => Ok(...);

    [HttpGet("status")]
    [UsageBucket("other")]             // an action can override the bucket
    public IActionResult Status() => Ok(...);
}
```

That's it — tagged endpoints are now checked before running (returning `402 Payment Required` with an
`X-Usage-Reset` header when a bucket is enforced and exhausted) and record one call after.

## Recording richer usage (tokens / cost)

The middleware records **one call** per request. For token/cost accounting (e.g. after an LLM call), inject
`IUsageMeter` and record explicitly:

```csharp
public class AgentService
{
    private readonly IUsageMeter _meter;
    public AgentService(IUsageMeter meter) => _meter = meter;

    public async Task<Result> RunAsync(Prompt p)
    {
        // Optional explicit pre-check (the middleware already gates the endpoint):
        var check = _meter.Check("agent");
        if (!check.Allowed)
            throw new QuotaExceededException(check.Tier, check.ResetAtUtc);

        var completion = await _llm.CompleteAsync(p);

        // Record the real token + cost usage for this call:
        _meter.Record(new UsageRecord("agent", Calls: 0, Tokens: completion.TotalTokens, CostCents: completion.CostCents));
        return completion.Result;
    }
}
```

> `Calls: 0` here because the middleware already counted the call; this record adds only tokens/cost.

## Driving a "usage meter" UI

`Check` returns everything a usage display needs — expose it via an endpoint (e.g. `GET /usage/me`):

```csharp
var check = _meter.Check("agent");
// check.Tier, check.State, check.ResetAtUtc
// check.Dimensions -> [{ Name:"calls", Used:37, Limit:50, Percent:74, State:Ok }, ...]
```

## Configuration (`appsettings.json`)

```jsonc
"UsageMetering": {
  "Enabled": true,
  "DefaultEnforcement": "Enforce",   // Off | Monitor | Enforce
  "WarnAtPercent": 80,
  "CriticalAtPercent": 95,
  "ResetCadence": "CalendarMonth",
  "ResetTimeZone": "UTC",
  "DefaultFailMode": "Open",         // Open | Closed
  "DefaultTier": "free",             // used when no TierMappings entry matches

  // Privilege → tier rules. "priority" is the tie-breaker when a caller holds more than one mapped
  // privilege (e.g. both paid-user AND admin-user): the highest priority wins, so that user resolves
  // to "admin". It is compared by number, NOT by list order, so reordering these entries changes
  // nothing. Leave gaps (100/30/20) so a new tier can slot between existing ones later without
  // renumbering. No mapping matches → DefaultTier.
  "TierMappings": [
    { "privilege": "admin-user", "tier": "admin", "priority": 100 },
    { "privilege": "pro-user",   "tier": "pro",   "priority": 30  },
    { "privilege": "paid-user",  "tier": "paid",  "priority": 20  }
  ],

  // Per-tier, per-bucket limits. Any dimension left out is unlimited. Enforcement / failMode /
  // warnAtPercent fall back to the globals above when omitted.
  "Tiers": {
    "free": {
      "buckets": {
        "agent":     { "enforcement": "Enforce", "callsPerMonth": 50,   "tokensPerMonth": 200000, "failMode": "Closed" },
        "report":    { "enforcement": "Monitor", "callsPerMonth": 300 },
        "bulk-save": { "enforcement": "Monitor", "callsPerMonth": 10000 }
      }
    },
    "paid": {
      "buckets": {
        "agent":  { "callsPerMonth": 1000, "tokensPerMonth": 5000000, "failMode": "Closed" },
        "report": { "callsPerMonth": 3000 }
      }
    },
    "admin": { "unlimited": true }   // bypasses every bucket
  }
}
```

**Adding a new tier is config-only:** add a `TierMappings` row (mapping a privilege to the tier name) and a
`Tiers` block with its limits — no code change.

**Resolution precedence for a limit:** `per-user override → tier's bucket entry → global default`.

## Enforcement semantics

- **`Off`** — the bucket is not counted or checked.
- **`Monitor`** — usage is counted and evaluated; going over the limit is **logged as a would-be-block** but
  the request is **allowed**. Use this to calibrate limits against real traffic before turning on enforcement.
- **`Enforce`** — going over the limit returns `402 Payment Required` (`X-Usage-Reset` header + a JSON body
  `{ error: "usage_quota_exceeded", bucket, tier, state, resetAt }`).
- Modes and limits are **hot-reloadable** via `IOptionsMonitor` — change config and it takes effect live,
  no redeploy.

## Where the counts live, and when they are synced

Two settings decide how a check and a record are carried out. Code that uses `IUsageMeter` is the same in
all four combinations; prefer `CheckAsync` / `RecordAsync`.

| | `SyncMode: Foreground` (default) | `SyncMode: Background` |
|---|---|---|
| **`Store: Sql`** (default) — the host owns the store (`IUsageStore`) | Every check reads the store and every record writes it. Exact. | Checks and records work on counts in memory. A background service writes the increments and reads the totals back. |
| **`Store: Api`** — another service keeps the counts (`IRemoteUsageClient`) | Every check and record is a request to that service's `usage/check` / `usage/record`. Exact. | Checks and records work on memory. A background service posts the increments and reads the allowance back, as each user. |

```jsonc
"UsageMetering": {
  "Store": "Sql",                    // or "Api"
  "SyncMode": "Background",
  "ForegroundBuckets": [ "agent" ],  // always exact, whatever SyncMode says
  "CounterFlushSeconds": 5,          // how often the background sync runs
  "CounterCacheTtlSeconds": 5,       // how old an active user's count may get before it is re-read
  "CounterIdleEvictSeconds": 3600,   // an entry untouched this long is dropped from memory
  "Api": { "BaseUrl": "https://api.example.com/tiv" }   // Store: Api only
}
```

**What background sync does**

- For each (user, bucket, month) it holds two numbers: the count last read from the store, and the usage
  recorded in this process since the last sync. A check compares their sum to the limit.
- The first call for a user loads their count (and limit override) in the foreground. Every call after that
  is served from memory.
- Each sync pass makes at most three batched calls: one write of all waiting increments, one read of the
  counts of users active since their last refresh, and one read of their overrides. The write returns the
  new totals, so it is also the read-back. A user who is idle costs nothing.
- It is eventually consistent. A user at a limit can get a few extra calls through before the next sync —
  what they can make in one interval, times the number of processes. Those calls are still counted, and the
  next sync refuses. List a bucket in `ForegroundBuckets` when one call is too expensive for that.
- A failed write keeps its increment and is retried on the next pass. Stopping the host runs one last write.
  A process that dies loses at most one interval of counts.
- With the detail log on, a host's store sees one write per sync per (user, bucket) with summed counts,
  not one per call.

**Making the store batch (`Store: Sql`)** — `IUsageStore.GetCurrentMany` / `IncrementMany` and
`IUsageOverrideStore.GetOverrides` have default implementations that loop over the one-at-a-time methods, so
an existing store works unchanged. Override them with a single query each to get one round trip per pass.
`IncrementMany` must return a total for exactly the increments it wrote (anything missing is retried) and
throw only when it wrote nothing.

**Using another service's counts (`Store: Api`)** — the built-in `HttpUsageClient` calls
`{Api:BaseUrl}/usage/check?bucket=…` and `POST {Api:BaseUrl}/usage/record`, and
who the caller is comes from an `IUsageCallerAccessor` that the host registers. A web host can use the one in
freebyTech.Common.Web (`services.AddUsageCallerFromHttpContext()`), which takes the user (`sub` claim) and
bearer token from the current request; a command-line service supplies its own.
Register your own `IRemoteUsageClient` before `AddUsageMetering` to replace the built-in client.
The other service resolves tiers and limits, so this host needs no `Tiers` configuration and no
`IPrivilegeChecker` / `ICurrentUserAccessor` unless it also uses the middleware. Because that service
authenticates each call as the user, background sync keeps the user's latest bearer token in memory with
their entry while it has something to sync, and clears it once it has not. After three failed syncs in a
row (an expired token, say) an entry waits for the user's next call.

## Testing

`UsageDecider` is pure, so decisions test without any host:

```csharp
Assert.Equal("admin", UsageDecider.ResolveTier(options, new FakePrivileges("paid-user", "admin-user")));

var limits = UsageDecider.ResolveLimits(options, tier: "free", bucket: "agent", ovr: null);
var (overLimit, state) = UsageDecider.Evaluate(new BucketCounters(Calls: 50, Tokens: 0, CostCents: 0), limits);
Assert.True(overLimit);
```

The engine tests against `InMemoryUsageStore` + fake ports (see `freebyTech.Common.Tests/Metering`).

## Extending

- **Durable storage** — implement `IUsageStore` (SQL/Redis) and register it; the default in-memory store
  resets on restart and is per-process only. Set `SyncMode: Background` to put the built-in buffered counter
  in front of it (see "Where the counts live, and when they are synced").
- **Custom tier logic** — replace `IUsageContextResolver` if you need resolution beyond privilege→tier.
- **Cross-language services** — non-.NET services (Python, Node) meter by calling small `/usage/check` and
  `/usage/record` HTTP endpoints your host exposes over this same engine.
