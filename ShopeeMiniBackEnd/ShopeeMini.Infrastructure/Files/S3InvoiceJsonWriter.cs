using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Configuration;
using ShopeeMini.Application.Interfaces;
using ShopeeMini.Domain.Entities;

namespace ShopeeMini.Infrastructure.Files;

/// <summary>
/// Ghi hóa đơn JSON lên S3 thay vì ổ đĩa. Dùng khi chạy trên Lambda, vì ổ đĩa của Lambda chỉ đọc.
/// Được chọn khi cấu hình <c>InvoiceStorage:Bucket</c> có giá trị (xem DependencyInjection).
/// </summary>
public class S3InvoiceJsonWriter : IInvoiceJsonWriter
{
    private readonly IAmazonS3 _s3;
    private readonly string _bucket;
    private readonly string _prefix;

    public S3InvoiceJsonWriter(IAmazonS3 s3, IConfiguration configuration)
    {
        _s3 = s3;
        _bucket = configuration["InvoiceStorage:Bucket"]
            ?? throw new InvalidOperationException("Missing 'InvoiceStorage:Bucket' configuration.");
        _prefix = (configuration["InvoiceStorage:Prefix"] ?? "invoices").Trim('/');
    }

    public async Task<string> WriteInvoiceAsync(Order order, CancellationToken cancellationToken = default)
    {
        var key = $"{_prefix}/{order.OrderCode}.json";

        await _s3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = _bucket,
            Key = key,
            ContentType = "application/json",
            ContentBody = JsonSerializer.Serialize(InvoiceSnapshot.From(order), InvoiceSnapshot.SerializerOptions)
        }, cancellationToken);

        return $"s3://{_bucket}/{key}";
    }
}
