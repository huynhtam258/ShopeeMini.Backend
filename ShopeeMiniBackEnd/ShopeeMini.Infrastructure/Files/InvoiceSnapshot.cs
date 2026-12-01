using System.Text.Json;
using ShopeeMini.Domain.Entities;

namespace ShopeeMini.Infrastructure.Files;

/// <summary>Nội dung JSON của hóa đơn, dùng chung cho writer ghi ổ đĩa và writer ghi S3.</summary>
internal static class InvoiceSnapshot
{
    public static readonly JsonSerializerOptions SerializerOptions = new() { WriteIndented = true };

    public static object From(Order order) => new
    {
        order.OrderCode,
        order.UserId,
        order.TotalAmount,
        Status = order.Status.ToString(),
        order.CreatedAt,
        Items = order.Items.Select(i => new
        {
            i.ProductSkuId,
            i.ProductNameSnapshot,
            i.VariantNameSnapshot,
            i.UnitPrice,
            i.DiscountPercentApplied,
            i.Quantity,
            i.LineTotal
        })
    };
}
