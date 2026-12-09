using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace freebyTech.Common.Metering;

/// <summary>
/// Default <see cref="IRemoteUsageClient"/>: calls <c>GET usage/check</c> and <c>POST usage/record</c>
/// on the service at <see cref="UsageApiOptions.BaseUrl"/>, with the caller's bearer token. These are
/// the endpoints a host of the "Sql" store exposes over its own <see cref="IUsageMeter"/>.
/// </summary>
public sealed class HttpUsageClient : IRemoteUsageClient
{
  /// <summary>The name of the <see cref="HttpClient"/> used, for a host that wants to configure it.</summary>
  public const string ClientName = "freebyTech.UsageMetering";

  private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

  private readonly IHttpClientFactory _clients;
  private readonly IOptionsMonitor<UsageMeteringOptions> _options;

  public HttpUsageClient(IHttpClientFactory clients, IOptionsMonitor<UsageMeteringOptions> options)
  {
    _clients = clients;
    _options = options;
  }

  /// <inheritdoc />
  public Task<UsageCheckResult> CheckAsync(UsageCaller caller, string bucket, CancellationToken cancellationToken = default)
  {
    var api = _options.CurrentValue.Api;
    var request = new HttpRequestMessage(HttpMethod.Get, $"{Url(api, api.CheckPath)}?bucket={Uri.EscapeDataString(bucket)}");
    return SendAsync(request, caller, cancellationToken);
  }

  /// <inheritdoc />
  public Task<UsageCheckResult> RecordAsync(UsageCaller caller, UsageRecord record, CancellationToken cancellationToken = default)
  {
    var api = _options.CurrentValue.Api;
    var request = new HttpRequestMessage(HttpMethod.Post, Url(api, api.RecordPath))
    {
      Content = JsonContent.Create(new { bucket = record.Bucket, calls = record.Calls, tokens = record.Tokens, costCents = record.CostCents })
    };
    return SendAsync(request, caller, cancellationToken);
  }

  private async Task<UsageCheckResult> SendAsync(HttpRequestMessage request, UsageCaller caller, CancellationToken cancellationToken)
  {
    using (request)
    {
      if (!string.IsNullOrEmpty(caller.BearerToken))
      {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", caller.BearerToken);
      }

      using var response = await _clients.CreateClient(ClientName).SendAsync(request, cancellationToken);
      response.EnsureSuccessStatusCode();
      return await response.Content.ReadFromJsonAsync<UsageCheckResult>(Json, cancellationToken)
        ?? throw new InvalidOperationException("The usage service returned an empty answer.");
    }
  }

  private static string Url(UsageApiOptions api, string path)
  {
    if (string.IsNullOrWhiteSpace(api.BaseUrl))
    {
      throw new InvalidOperationException($"{UsageMeteringOptions.SectionName}:Api:BaseUrl must be set when the usage store is \"{UsageMeteringOptions.ApiStore}\".");
    }
    return $"{api.BaseUrl.TrimEnd('/')}/{path.TrimStart('/')}";
  }
}
