using System.Reflection;
using Umbraco.Commerce.Core.Models;

namespace Relewise.Integrations.Umbraco.Tests.Commerce;

internal static class CommerceTestEntities
{
    // Commerce construction and state setters are internal. Build snapshots without the Commerce database.
    public static T Create<T>(params object[] arguments) where T : class
    {
        return (T)Activator.CreateInstance(
            typeof(T),
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: arguments,
            culture: null)!;
    }

    public static void Set<T>(T target, string property, object value) where T : class
    {
        typeof(T).GetProperty(property)!.SetValue(target, value);
    }

    public static CurrencyReadOnly Currency(Guid currencyId, Guid storeId, string code)
    {
        var state = Create<CurrencyState>(arguments: [storeId, currencyId, false]);
        Set(state, nameof(CurrencyState.Code), code);

        return Create<CurrencyReadOnly>(state);
    }
}
