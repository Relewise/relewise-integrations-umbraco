using System;
using System.Net.Http;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Polly;
using Relewise.Client;
using Relewise.Client.Extensions;

namespace Relewise.Integrations.Umbraco.Indexing;

internal sealed class IntegrationTransport : IDisposable
{
    private readonly HttpClient _client = CreateClient(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    });

    public static ITracker GetTracker(IRelewiseClientFactory clients, IServiceProvider services)
    {
        var tracker = clients.GetClient<ITracker>(Constants.ClientNames.Integration);
        if (services.GetService<IntegrationTransport>() is { } transport)
            tracker.OverriddenHttpClient ??= transport._client;

        return tracker;
    }

    public static HttpClient CreateClient(HttpMessageHandler handler)
    {
        // The SDK supplies a single cancellation budget covering all attempts and delays.
        ResiliencePipeline<HttpResponseMessage> pipeline = new ResiliencePipelineBuilder<HttpResponseMessage>()
            .AddRetry(new HttpRetryStrategyOptions
            {
                MaxRetryAttempts = 2,
                Delay = TimeSpan.FromSeconds(1),
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                ShouldRetryAfterHeader = true
            })
            .Build();

        return new HttpClient(new ResilienceHandler(pipeline) { InnerHandler = handler })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public void Dispose() => _client.Dispose();
}
