using System.Text.Json;
using Microsoft.Extensions.Configuration;
using ShopeeMini.Application.Interfaces;
using ShopeeMini.Domain.Entities;

namespace ShopeeMini.Infrastructure.Files;

public class InvoiceJsonWriter : IInvoiceJsonWriter
{
    private readonly string _directory;

    public InvoiceJsonWriter(IConfiguration configuration)
    {
        _directory = configuration["InvoiceStorage:Directory"] ?? "App_Data/invoices";
        Directory.CreateDirectory(_directory);
    }

    public async Task<string> WriteInvoiceAsync(Order order, CancellationToken cancellationToken = default)
    {
        var snapshot = InvoiceSnapshot.From(order);

        var fileName = $"{order.OrderCode}.json";
        var path = Path.Combine(_directory, fileName);

        await using var stream = File.Create(path);
        await JsonSerializer.SerializeAsync(stream, snapshot, InvoiceSnapshot.SerializerOptions, cancellationToken);

        return path;
    }
}
