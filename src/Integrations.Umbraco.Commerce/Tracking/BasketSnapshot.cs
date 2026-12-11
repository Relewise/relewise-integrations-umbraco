using System;
using System.Linq;
using Relewise.Client.DataTypes;
using Umbraco.Commerce.Core.Models;

namespace Relewise.Integrations.Umbraco.Commerce.Tracking;

internal sealed record BasketSnapshot(Guid CurrencyId, decimal Subtotal, BasketSnapshot.Line[] Lines)
{
    public static BasketSnapshot Read(OrderReadOnly order, IRelewiseOrderLineIdResolver ids)
    {
        Line[] lines = [.. order.OrderLines
            .Select(line => new Line(ids.Resolve(line), line.Quantity, line.TotalPrice.Value.WithoutTax))
            .OrderBy(line => line.Ids.ProductId, StringComparer.Ordinal)
            .ThenBy(line => line.Ids.VariantId, StringComparer.Ordinal)
            .ThenBy(line => line.Quantity)
            .ThenBy(line => line.Total)];

        return new BasketSnapshot(order.CurrencyId, order.SubtotalPrice.Value.WithoutTax, lines);
    }

    public bool ChangedFrom(BasketSnapshot? previous)
    {
        return previous == null ? Lines.Length > 0
            : CurrencyId != previous.CurrencyId || Subtotal != previous.Subtotal ||
              !Lines.SequenceEqual(previous.Lines);
    }

    public LineItem[] Items()
    {
        return [.. Lines.Select(line => new LineItem(line.Ids, (float)line.Quantity, line.Total))];
    }

    internal sealed record Line(ProductAndVariantId Ids, decimal Quantity, decimal Total)
    {
        public bool Equals(Line? other)
        {
            return other != null && Ids.ProductId == other.Ids.ProductId && Ids.VariantId == other.Ids.VariantId &&
                   Quantity == other.Quantity && Total == other.Total;
        }

        public override int GetHashCode()
        {
            return HashCode.Combine(Ids.ProductId, Ids.VariantId, Quantity, Total);
        }
    }
}
