using Relewise.Client.Extensions.DependencyInjection;
using Relewise.Integrations.Umbraco.DemoStorefront.Features.Browsing;
using Relewise.Integrations.Umbraco.DemoStorefront.Features.Cart;
using Relewise.Integrations.Umbraco.DemoStorefront.Features.Recommendations;
using Relewise.Integrations.Umbraco.DemoStorefront.Integration;
using Relewise.Integrations.Umbraco.DemoStorefront.Integration.Converters;
using Relewise.Integrations.Umbraco.DemoStorefront.Integration.Indexing;
using Relewise.Integrations.Umbraco.DemoStorefront.Integration.Tracking;
using Relewise.Integrations.Umbraco.DemoStorefront.Seeding;
using Relewise.Integrations.Umbraco.DemoStorefront.Setup;
using Relewise.Integrations.Umbraco.DemoStorefront.Site;
using Relewise.Integrations.Umbraco.Services;
using Umbraco.Cms.Core.HostedServices;
using Umbraco.Cms.Core.Notifications;
using static Relewise.Integrations.Umbraco.DemoStorefront.DemoConstants;

namespace Relewise.Integrations.Umbraco.DemoStorefront;

internal static class Program
{
    private static async Task Main(string[] args)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

        builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false);
        builder.Configuration.AddJsonFile("local.settings.json", optional: true, reloadOnChange: false);
        builder.Configuration.AddEnvironmentVariables();

        builder.Host.UseDefaultServiceProvider(options =>
        {
            options.ValidateScopes = true;
            options.ValidateOnBuild = true;
        });

        if (!builder.Environment.IsDevelopment())
        {
            throw new InvalidOperationException("This example must run in Development.");
        }

        bool connected = DemoSetup.HasRelewiseConfiguration(builder.Configuration);

        DemoSetup.ConfigureLocalInstallation(builder);

        builder.Services.AddDistributedMemoryCache();

        builder.Services.AddSession(options =>
        {
            options.Cookie.Name = "fieldwork-cart";
            options.Cookie.HttpOnly = true;
            options.Cookie.IsEssential = true;
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.IdleTimeout = TimeSpan.FromHours(8);
        });

        builder.Services.AddAntiforgery();

        builder.Services.AddScoped<PriceConverter>();
        builder.Services.AddScoped(services =>
            DemoMarket.Current(services.GetRequiredService<IHttpContextAccessor>().HttpContext));
        builder.Services.AddScoped<IRelewiseUserLocator, StorefrontUserLocator>();

        IUmbracoBuilder umbraco = builder
            .CreateUmbracoBuilder()
            .AddBackOffice()
            .AddWebsite()
            .AddDeliveryApi()
            .AddComposers();

        if (connected)
        {
            builder.Services.AddRelewise(options => options.ReadFromConfiguration(builder.Configuration));

            builder.Services.AddAsyncValueConverter<ImageUrlConverter>();

            umbraco.AddNotificationHandler<ContentIndexingNotification, EditorialSearchFields>();
            umbraco.AddRelewise(DemoConfiguration.Configure);
        }

        umbraco.Build();

        WebApplication app = builder.Build();

        await app.BootUmbracoAsync();
        await DemoSeed.InitializeAsync(app.Services);

        if (connected)
        {
            // Export the completed tree after seeding and migrations, including on a fresh installation.
            app.Lifetime.ApplicationStarted.Register(() => app.Services
                .GetRequiredService<IBackgroundTaskQueue>()
                .QueueBackgroundWorkItem(async token => await app.Services
                    .GetRequiredService<IExportContentService>()
                    .ExportAllAsync(new ExportAllContent(false), token)));
        }

        app.UseSession();

        app.Use(async (context, next) =>
        {
            if (connected && !context.Request.Cookies.ContainsKey(Cookies.Visitor))
            {
                var id = Guid.NewGuid()
                    .ToString("N");

                context.Items[Cookies.Visitor] = id;
                context.Response.Cookies.Append(
                    Cookies.Visitor,
                    id,
                    new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Lax }
                );
            }

            await next(context);
        });

        app.UseUmbraco()
            .WithMiddleware(context =>
            {
                context.UseBackOffice();
                context.UseWebsite();

                app.Use(DemoConnection.InvokeAsync);

                if (connected)
                {
                    context.TrackEntityViews();
                }
            })
            .WithEndpoints(context =>
            {
                context.UseBackOfficeEndpoints();
                context.UseWebsiteEndpoints();
            });

        app.MapGet("/", (HttpContext http) => Results.Redirect(DemoMarket.Current(http).HomeUrl));
        app.MapMarket();
        app.MapBrowsing();
        app.MapCart();
        app.MapRecommendations();

        await app.RunAsync();
    }
}
