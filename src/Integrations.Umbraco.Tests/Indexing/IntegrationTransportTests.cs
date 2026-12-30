using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Moq;
using Relewise.Client;
using Relewise.Client.DataTypes;
using Relewise.Client.Extensions;
using Relewise.Client.Extensions.DependencyInjection;
using Relewise.Client.Requests;
using Relewise.Integrations.Umbraco.Indexing;
using Relewise.Integrations.Umbraco.NotificationHandlers;
using Relewise.Integrations.Umbraco.Services;

namespace Relewise.Integrations.Umbraco.Tests.Indexing;

public class IntegrationTransportTests
{
    [Fact]
    public void ExportServiceHandlesMissingConfigurationAndPreservesCustomTrackerClient()
    {
        using var client = new HttpClient();
        var tracker = new Tracker(Guid.NewGuid(), "test", "https://localhost/") { OverriddenHttpClient = client };
        var clients = new Mock<IRelewiseClientFactory>();
        clients.SetupSequence(factory => factory.GetClient<ITracker>(Constants.ClientNames.Integration))
            .Throws<InvalidOperationException>()
            .Throws<ArgumentException>()
            .Returns(tracker);

        using var transport = new IntegrationTransport(Options.Create(new IntegrationRetryOptions()));
        var exporter = new ExportContentService(Mock.Of<IExportSystem>(), clients.Object, transport);

        Assert.Null(exporter.GetTrackerOrNull());
        Assert.Null(exporter.GetTrackerOrNull());
        Assert.Same(tracker, exporter.GetTrackerOrNull());
        Assert.Same(client, tracker.OverriddenHttpClient);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyIntegrationWritesOptIntoRetriesByDefault(bool disable)
    {
        var services = new ServiceCollection();
        var builder = new UmbracoSearchTestBuilder(services);
        services.AddSingleton(builder.Config);
        if (disable)
            builder.Config["Relewise:Umbraco:IntegrationMaxRetryAttempts"] = "0";

        builder.AddRelewise();
        services.AddRelewise(options =>
        {
            options.DatasetId = Guid.NewGuid();
            options.ApiKey = "test";
            options.ServerUrl = new Uri("https://localhost/");
        });

        using ServiceProvider provider = services.BuildServiceProvider();
        var clients = provider.GetRequiredService<IRelewiseClientFactory>();
        var transport = provider.GetRequiredService<IntegrationTransport>();
        ITracker tracker = transport.GetTracker(clients);

        Assert.Equal(disable, tracker.OverriddenHttpClient == null);
        Assert.Null(clients.GetClient<ITracker>(Constants.ClientNames.BehavioralTracking).OverriddenHttpClient);
        Assert.Null(clients.GetClient<IDataAccessor>(Constants.ClientNames.Integration).OverriddenHttpClient);
    }

    [Theory]
    [InlineData(429, null, 2)]
    [InlineData(503, null, 3, null)]
    [InlineData(408, 2, 3)]
    [InlineData(503, 3, 4)]
    public async Task BuilderCanOverrideTheConfiguredRetryCount(
        int status,
        int? retryCount,
        int expected,
        string? configured = "1")
    {
        var services = new ServiceCollection();
        var builder = new UmbracoSearchTestBuilder(services);
        services.AddSingleton(builder.Config);
        if (configured != null)
            builder.Config["Relewise:Umbraco:IntegrationMaxRetryAttempts"] = configured;

        builder.AddRelewise(options =>
        {
            if (retryCount.HasValue)
                options.IntegrationMaxRetryAttempts = retryCount.Value;
        });

        using ServiceProvider provider = services.BuildServiceProvider();
        IntegrationRetryOptions retries = provider.GetRequiredService<IOptions<IntegrationRetryOptions>>().Value;
        var handler = new Responses((HttpStatusCode)status);
        using HttpClient client = IntegrationTransport.CreateClient(handler, retries);
        using var content = new StringContent("payload");
        using HttpResponseMessage response = await client.PostAsync("https://localhost/", content);
        Assert.Equal(status, (int)response.StatusCode);
        Assert.Equal(Enumerable.Repeat("payload", expected), handler.Bodies);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("2147483647")]
    public async Task StartupRejectsInvalidRetryCounts(string value)
    {
        HostApplicationBuilder builder = Host.CreateEmptyApplicationBuilder(settings: null);
        builder.Configuration["Relewise:Umbraco:IntegrationMaxRetryAttempts"] = value;
        new UmbracoSearchTestBuilder(builder.Services).AddRelewise();

        using IHost host = builder.Build();
        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());
        Assert.Contains("IntegrationMaxRetryAttempts", error.Message);
    }

    [Theory]
    [InlineData(408, 3)]
    [InlineData(429, 3)]
    [InlineData(503, 3)]
    [InlineData(400, 1)]
    [InlineData(401, 1)]
    [InlineData(403, 1)]
    [InlineData(422, 1)]
    public async Task PostRetriesAreBoundedAndExcludePermanentFailures(int status, int expected)
    {
        var handler = new Responses((HttpStatusCode)status);
        using HttpClient client = IntegrationTransport.CreateClient(handler, new IntegrationRetryOptions());
        using var content = new StringContent("payload");
        using HttpResponseMessage response = await client.PostAsync("https://localhost/", content);
        Assert.Equal(status, (int)response.StatusCode);
        Assert.Equal(Enumerable.Repeat("payload", expected), handler.Bodies);
    }

    [Fact]
    public async Task SdkResendsTheSameSerializedDeletionAfterRejection()
    {
        var handler = new Responses(HttpStatusCode.TooManyRequests, HttpStatusCode.OK);
        using HttpClient client = IntegrationTransport.CreateClient(handler, new IntegrationRetryOptions());
        var tracker = new Tracker(Guid.NewGuid(), "test", "https://localhost/") { OverriddenHttpClient = client };
        var entity = new DeletedEntity(typeof(Product), "product", Guid.NewGuid(), Synchronize: true);
        Trackable[] items = [EntityExportDelivery.DeleteIdentity(entity)];

        await tracker.TrackAsync(items, CancellationToken.None);

        Assert.Equal(2, handler.Bodies.Count);
        Assert.NotEmpty(handler.Bodies[0]);
        Assert.Equal(handler.Bodies[0], handler.Bodies[1]);
    }

    [Fact]
    public async Task OnlyTheFailedRequestIsRepeated()
    {
        var handler = new Responses(HttpStatusCode.OK, HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK);
        using HttpClient client = IntegrationTransport.CreateClient(handler, new IntegrationRetryOptions());
        foreach (string body in new[] { "update", "delete" })
        {
            using var content = new StringContent(body);
            using HttpResponseMessage response = await client.PostAsync("https://localhost/", content);
            response.EnsureSuccessStatusCode();
        }

        Assert.Equal(["update", "delete", "delete"], handler.Bodies);
    }

    [Fact]
    public async Task CancellationInterruptsRetryAfter()
    {
        var handler = new Responses(HttpStatusCode.TooManyRequests) { Delay = TimeSpan.FromMinutes(1) };
        using HttpClient client = IntegrationTransport.CreateClient(handler, new IntegrationRetryOptions());
        using var content = new StringContent("payload");
        using var cancellation = new CancellationTokenSource();
        Task<HttpResponseMessage> request = client.PostAsync("https://localhost/", content, cancellation.Token);
        await handler.Sent.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Single(handler.Bodies);
    }

    private sealed class Responses(params HttpStatusCode[] statuses) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];
        public TaskCompletionSource Sent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TimeSpan Delay { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken token)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(token));
            var response = new HttpResponseMessage(statuses[Math.Min(Bodies.Count, statuses.Length) - 1]);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(Delay);
            Sent.TrySetResult();
            return response;
        }
    }
}
