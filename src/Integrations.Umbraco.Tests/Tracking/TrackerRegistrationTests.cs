using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Relewise.Client;
using Relewise.Client.Extensions;
using Relewise.Client.Extensions.DependencyInjection;
using Relewise.Integrations.Umbraco.Tests.Indexing;

namespace Relewise.Integrations.Umbraco.Tests.Tracking;

public class TrackerRegistrationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TrackersInheritSdkDefaultsIndependently(bool sdkFirst)
    {
        var services = new ServiceCollection();
        var dataset = Guid.NewGuid();
        var integrationDataset = Guid.NewGuid();

        void Configure(RelewiseOptionsBuilder options)
        {
            options.DatasetId = dataset;
            options.ApiKey = "default-key";
            options.ServerUrl = new Uri("https://localhost:5000/");
            options.Tracker.Timeout = TimeSpan.FromSeconds(7);
            options.Named.Add("Relewise_UmbracoClientName", integration =>
            {
                integration.Tracker.DatasetId = integrationDataset;
                integration.Tracker.ApiKey = "integration-key";
                integration.Tracker.ServerUrl = new Uri("https://localhost:5001/");
            });
        }

        if (sdkFirst)
            services.AddRelewise(Configure);

        new UmbracoSearchTestBuilder(services).AddRelewise();

        if (!sdkFirst)
            services.AddRelewise(Configure);

        using ServiceProvider provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IRelewiseClientFactory>();
        var integration = factory.GetClient<ITracker>(Constants.ClientNames.Integration);
        var behavioral = factory.GetClient<ITracker>(Constants.ClientNames.BehavioralTracking);

        Assert.NotSame(integration, behavioral);
        Assert.Equal(integrationDataset, integration.DatasetId);
        Assert.Equal("https://localhost:5001/", integration.ServerUrl);
        Assert.Equal(dataset, behavioral.DatasetId);
        Assert.Equal("https://localhost:5000/", behavioral.ServerUrl);
        Assert.Equal("default-key", factory.GetOptions<ITracker>(Constants.ClientNames.BehavioralTracking).ApiKey);
        Assert.Equal(TimeSpan.FromSeconds(2), behavioral.Timeout);
        Assert.Equal(TimeSpan.FromMinutes(2), integration.Timeout);
        Assert.Equal(TimeSpan.FromSeconds(7), factory.GetClient<ITracker>().Timeout);
    }

    [Fact]
    public void NamedTrackerSettingsOverrideBothTimeoutsFromConfiguration()
    {
        var settings = new Dictionary<string, string?>
        {
            ["Relewise:DatasetId"] = Guid.NewGuid().ToString(),
            ["Relewise:ApiKey"] = "default-key",
            ["Relewise:Named:Relewise_UmbracoClientName:Tracker:Timeout"] = "00:00:45",
            ["Relewise:Named:Relewise_UmbracoBehavioralTracking:Tracker:Timeout"] = "00:00:04"
        };
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        var services = new ServiceCollection();
        services.AddRelewise(options => options.ReadFromConfiguration(configuration));
        new UmbracoSearchTestBuilder(services).AddRelewise();

        using ServiceProvider provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IRelewiseClientFactory>();
        var integration = factory.GetClient<ITracker>(Constants.ClientNames.Integration);
        var behavioral = factory.GetClient<ITracker>(Constants.ClientNames.BehavioralTracking);

        Assert.Equal(TimeSpan.FromSeconds(45), integration.Timeout);
        Assert.Equal(TimeSpan.FromSeconds(4), behavioral.Timeout);
        Assert.Equal(integration.DatasetId, behavioral.DatasetId);
    }
}
