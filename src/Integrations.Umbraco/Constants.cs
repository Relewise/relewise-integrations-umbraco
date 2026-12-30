namespace Relewise.Integrations.Umbraco;

internal static class Constants
{
    public const string IntegrationMaxRetryAttempts = "Relewise:Umbraco:IntegrationMaxRetryAttempts";
    public const string UseContentCacheNotifications = "Relewise:Umbraco:UseContentCacheNotifications";
    public const string DisableContentCacheExports = "Relewise:Umbraco:DisableContentCacheExports";

    public static class ClientNames
    {
        public const string Integration = "Relewise_UmbracoClientName";
        public const string BehavioralTracking = "Relewise_UmbracoBehavioralTracking";
    }

    public static class Api
    {
        public const string Name = "relewisedashboard";
    }
}
