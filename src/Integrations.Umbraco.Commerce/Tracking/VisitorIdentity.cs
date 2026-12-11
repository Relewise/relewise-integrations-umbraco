using System;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Relewise.Client.DataTypes;

namespace Relewise.Integrations.Umbraco.Commerce.Tracking;

internal sealed class VisitorIdentity(
    IRelewiseUserLocator locator,
    IHttpContextAccessor http,
    IDataProtectionProvider protection)
{
    private const string CookieName = "rwCommerceIdentity";
    private static readonly object RequestBinding = new();

    public bool HasRequest => http.HttpContext != null;

    public Task<User> GetUserAsync(CancellationToken token)
    {
        return locator.GetUserAsync().WaitAsync(token);
    }

    public string? BoundCustomer(string? temporaryId)
    {
        HttpContext? context = http.HttpContext;

        if (context == null || string.IsNullOrWhiteSpace(temporaryId))
        {
            return null;
        }

        if (context.Items.TryGetValue(RequestBinding, out object? value) &&
            value is Binding current && current.TemporaryId == temporaryId)
        {
            return current.CustomerId;
        }

        if (!context.Request.Cookies.TryGetValue(CookieName, out string? cookie))
        {
            return null;
        }

        try
        {
            var binding = JsonSerializer.Deserialize<Binding>(Protector().Unprotect(cookie));
            return binding?.TemporaryId == temporaryId ? binding.CustomerId : null;
        }
        catch (Exception error) when (error is CryptographicException or JsonException)
        {
            return null;
        }
    }

    public void Remember(string temporaryId, string customerId)
    {
        if (http.HttpContext is not { } context)
        {
            return;
        }

        var binding = new Binding(temporaryId, customerId);
        context.Items[RequestBinding] = binding;

        if (!context.Response.HasStarted)
        {
            context.Response.Cookies.Append(CookieName, Protector().Protect(JsonSerializer.Serialize(binding)),
                new CookieOptions
                {
                    HttpOnly = true,
                    Secure = context.Request.IsHttps,
                    SameSite = SameSiteMode.Lax,
                    Path = context.Request.PathBase.HasValue ? context.Request.PathBase.Value : "/"
                });
        }
    }

    private IDataProtector Protector()
    {
        return protection.CreateProtector("Relewise.Umbraco.Commerce.VisitorIdentity");
    }

    private sealed record Binding(string TemporaryId, string CustomerId);
}
