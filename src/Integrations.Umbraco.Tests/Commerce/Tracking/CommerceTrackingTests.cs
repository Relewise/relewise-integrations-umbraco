using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Relewise.Client;
using Relewise.Client.DataTypes;
using Relewise.Client.Requests;
using Relewise.Integrations.Umbraco.Commerce;
using Relewise.Integrations.Umbraco.Commerce.Tracking;
using Relewise.Integrations.Umbraco.Services;
using Umbraco.Commerce.Common;
using Umbraco.Commerce.Core.Models;
using Umbraco.Commerce.Core.Services;
using RelewiseOrder = Relewise.Client.DataTypes.Order;

namespace Relewise.Integrations.Umbraco.Tests.Commerce.Tracking;

public class CommerceTrackingTests
{
    private readonly Guid _storeId = Guid.NewGuid();
    private readonly Guid _orderId = Guid.NewGuid();
    private readonly Guid _currencyId = Guid.NewGuid();
    private readonly Mock<IOrderService> _orders = new();
    private readonly Mock<IRelewiseUserLocator> _locator = new();
    private readonly Mock<IRelewiseCustomerIdResolver> _customers = new();
    private readonly HttpContextAccessor _http = new();
    private readonly List<Trackable> _events = [];

    [Fact]
    public async Task MemberLoginLinksTheExistingTemporaryIdOnlyOnceAcrossAccountSwitch()
    {
        _http.HttpContext = new DefaultHttpContext();
        _locator.Setup(locator => locator.GetUserAsync()).ReturnsAsync(User.ByTemporaryId("visitor"));
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        _customers.Setup(resolver => resolver.ResolveAsync(first.ToString("D"), It.IsAny<CancellationToken>()))
            .ReturnsAsync("account-1");
        _customers.Setup(resolver => resolver.ResolveAsync(second.ToString("D"), It.IsAny<CancellationToken>()))
            .ReturnsAsync("account-2");
        CommerceTracking tracking = Tracking();

        await tracking.MemberLoginAsync(first, CancellationToken.None);
        await tracking.MemberLoginAsync(first, CancellationToken.None);
        await tracking.MemberLoginAsync(second, CancellationToken.None);

        var update = Assert.IsType<UserUpdate>(Assert.Single(_events));
        Assert.Equal("visitor", update.User!.TemporaryId);
        Assert.Equal("account-1", update.User!.AuthenticatedId);
        Assert.Single(_http.HttpContext.Response.Headers.SetCookie);
    }

    [Fact]
    public async Task NoLinkWhenLocatorIsAnonymous()
    {
        _http.HttpContext = new DefaultHttpContext();
        _locator.Setup(locator => locator.GetUserAsync()).ReturnsAsync(User.Anonymous());
        CommerceTracking tracking = Tracking();

        await tracking.MemberLoginAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.Empty(_events);
        Assert.Equal(0, _http.HttpContext.Response.Headers.SetCookie.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CheckoutLinksOnceAndPurchasesUseTheResolvedCustomer(bool linkedAtLogin)
    {
        _http.HttpContext = new DefaultHttpContext();
        var member = Guid.NewGuid();
        _locator.Setup(locator => locator.GetUserAsync()).ReturnsAsync(User.ByTemporaryId("guest"));
        _customers.Setup(resolver => resolver.ResolveAsync(member.ToString("D"), It.IsAny<CancellationToken>()))
            .ReturnsAsync("account-1");
        OrderReadOnly saved = Basket(
            quantity: 1m,
            lineTotal: 42m,
            subtotal: 39m,
            signedIn: true,
            assignment: member.ToString("D"));
        _orders.Setup(service => service.GetOrderAsync(_orderId)).ReturnsAsync(saved);
        CommerceTracking tracking = Tracking();

        if (linkedAtLogin)
        {
            await tracking.MemberLoginAsync(member, CancellationToken.None);
        }

        await tracking.AssignedAsync(_orderId, "superseded-reference", CancellationToken.None);
        await tracking.AssignedAsync(_orderId, member.ToString("D"), CancellationToken.None);
        await tracking.AssignedAsync(_orderId, member.ToString("D"), CancellationToken.None);

        _http.HttpContext = null;
        await tracking.FinalizedAsync(saved, CancellationToken.None);

        Assert.Collection(
            _events,
            trackable =>
            {
                var update = Assert.IsType<UserUpdate>(trackable);
                Assert.Equal("guest", update.User!.TemporaryId);
                Assert.Equal("account-1", update.User.AuthenticatedId);
            },
            trackable => Assert.Equal("account-1", Assert.IsType<RelewiseOrder>(trackable).User!.AuthenticatedId));
    }

    [Fact]
    public async Task SendsDiscountedBasketWithExactIdsAndAnEmptySnapshotWhenLastItemIsRemoved()
    {
        _http.HttpContext = null;
        CommerceTracking tracking = Tracking();
        OrderReadOnly added = Basket(quantity: 1.5m, lineTotal: 42m, subtotal: 39m);
        OrderReadOnly changed = Basket(quantity: 2m, lineTotal: 56m, subtotal: 52m);
        OrderReadOnly empty = Basket(quantity: 0m, lineTotal: 0m, subtotal: 0m);
        var ids = new OrderLineIdResolverStub();

        _orders.Setup(service => service.GetOrderAsync(_orderId)).ReturnsAsync(added);
        await tracking.SendCartAsync(_orderId, previous: null, CancellationToken.None);
        await tracking.SendCartAsync(_orderId, BasketSnapshot.Read(added, ids), CancellationToken.None);

        _orders.Setup(service => service.GetOrderAsync(_orderId)).ReturnsAsync(changed);
        await tracking.SendCartAsync(_orderId, BasketSnapshot.Read(added, ids), CancellationToken.None);

        _orders.Setup(service => service.GetOrderAsync(_orderId)).ReturnsAsync(empty);
        await tracking.SendCartAsync(_orderId, BasketSnapshot.Read(changed, ids), CancellationToken.None);

        Cart[] carts = _events.Cast<Cart>().ToArray();
        Assert.Equal(3, carts.Length);
        LineItem line = Assert.Single(carts[0].LineItems!);
        Assert.Equal("catalog-product", line.Product.Id);
        Assert.Equal("catalog-variant", line.Variant!.Id);
        Assert.Equal(1.5f, line.Quantity);
        Assert.Equal(42m, line.LineTotal);
        Assert.Equal("GBP", carts[0].Subtotal!.Currency.Value);
        Assert.Equal(39m, carts[0].Subtotal!.Amount);
        Assert.Equal("guest", carts[0].User!.TemporaryId);
        Assert.Equal(2f, Assert.Single(carts[1].LineItems!).Quantity);
        Assert.Empty(carts[2].LineItems!);
        Assert.Equal(0m, carts[2].Subtotal!.Amount);
    }

    [Fact]
    public async Task PaymentCallbackUsesStoredIdentityAndDeduplicatesFinalizationInTheScope()
    {
        _http.HttpContext = null;
        OrderReadOnly saved = Basket(quantity: 1m, lineTotal: 42m, subtotal: 39m, signedIn: true);
        _orders.Setup(service => service.GetOrderAsync(_orderId)).ReturnsAsync(saved);
        CommerceTracking tracking = Tracking();

        await tracking.FinalizedAsync(saved, CancellationToken.None);
        await tracking.FinalizedAsync(saved, CancellationToken.None);

        var order = Assert.IsType<RelewiseOrder>(Assert.Single(_events));
        Assert.Equal("acceptance-order", order.OrderNumber);
        Assert.Equal("account-1", order.User!.AuthenticatedId);
        Assert.Equal(39m, order.Subtotal.Amount);
        Assert.Equal(42m, Assert.Single(order.LineItems).LineTotal);
        _locator.Verify(locator => locator.GetUserAsync(), Times.Never);
    }

    private CommerceTracking Tracking()
    {
        var currencies = new Mock<ICurrencyService>();
        currencies.Setup(service => service.GetCurrencyAsync(_currencyId))
            .ReturnsAsync(CommerceTestEntities.Currency(_currencyId, _storeId, "GBP"));
        var tracker = new Mock<ITracker>();
        tracker.Setup(value => value.TrackAsync(It.IsAny<IEnumerable<Trackable>>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<Trackable>, CancellationToken>((events, _) => _events.AddRange(events))
            .Returns(Task.CompletedTask);
        var export = new Mock<IExportContentService>();
        export.Setup(value => value.GetTrackerOrNull()).Returns(tracker.Object);
        var visitor = new VisitorIdentity(_locator.Object, _http, new EphemeralDataProtectionProvider());

        return new CommerceTracking(
            Mock.Of<IUnitOfWorkProvider>(),
            _orders.Object,
            currencies.Object,
            new OrderLineIdResolverStub(),
            _customers.Object,
            visitor,
            export.Object,
            NullLogger<CommerceTracking>.Instance);
    }

    private OrderReadOnly Basket(
        decimal quantity,
        decimal lineTotal,
        decimal subtotal,
        bool signedIn = false,
        string? assignment = null)
    {
        var state = CommerceTestEntities.Create<OrderState>(arguments: [_storeId, _orderId, _currencyId, false]);
        OrderSubtotalPrice subtotalPrice = OrderSubtotalPrice.ZeroValue(_currencyId);
        CommerceTestEntities.Set(
            subtotalPrice, nameof(OrderSubtotalPrice.Value), new Price(subtotal, 10m, _currencyId));
        CommerceTestEntities.Set(state, nameof(OrderState.SubtotalPrice), subtotalPrice.AsReadOnly());
        CommerceTestEntities.Set(state, nameof(OrderState.OrderNumber), "acceptance-order");
        state.Properties.Add("rwCommerceTemporaryId", new PropertyValue("guest", isServerSideOnly: true));
        if (signedIn)
        {
            state.Properties.Add("rwCommerceAuthenticatedId", new PropertyValue("account-1", isServerSideOnly: true));
        }

        if (assignment != null)
        {
            CommerceTestEntities.Set(state, nameof(OrderState.CustomerReference), assignment);
            state.Properties.Add("rwCommerceAssignmentLink", new PropertyValue(assignment, isServerSideOnly: true));
        }

        if (quantity > 0m)
        {
            var line = CommerceTestEntities.Create<OrderLineState>(
                _storeId, _orderId, _currencyId, Guid.NewGuid());
            OrderLineTotalPrice totalPrice = OrderLineTotalPrice.ZeroValue(_currencyId);
            CommerceTestEntities.Set(
                totalPrice, nameof(OrderLineTotalPrice.Value), new Price(lineTotal, 11m, _currencyId));
            CommerceTestEntities.Set(line, nameof(OrderLineState.TotalPrice), totalPrice.AsReadOnly());
            CommerceTestEntities.Set(line, nameof(OrderLineState.Quantity), quantity);
            state.OrderLines.Add(line);
        }

        return CommerceTestEntities.Create<OrderReadOnly>(state);
    }

    private sealed class OrderLineIdResolverStub : IRelewiseOrderLineIdResolver
    {
        public ProductAndVariantId Resolve(OrderLineReadOnly line)
        {
            return new ProductAndVariantId("catalog-product", "catalog-variant");
        }
    }
}
