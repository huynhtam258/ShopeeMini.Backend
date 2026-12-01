using Amazon.S3;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ShopeeMini.Application.Common.Models;
using ShopeeMini.Application.Interfaces;
using ShopeeMini.Infrastructure.Auth;
using ShopeeMini.Infrastructure.Files;
using ShopeeMini.Infrastructure.Persistence;

namespace ShopeeMini.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("Default")
            ?? throw new InvalidOperationException("Missing 'ConnectionStrings:Default' configuration.");

        services.AddDbContext<AppDbContext>(options =>
            options.UseNpgsql(connectionString));

        services.AddScoped<IAppDbContext>(sp => sp.GetRequiredService<AppDbContext>());

        services.Configure<JwtSettings>(configuration.GetSection(JwtSettings.SectionName));

        services.AddSingleton<IJwtService, JwtService>();
        services.AddSingleton<IPasswordHasher, BCryptPasswordHasher>();
        // Có InvoiceStorage:Bucket (trên AWS) thì ghi hóa đơn lên S3, không có (chạy local) thì ghi ra ổ đĩa.
        if (!string.IsNullOrWhiteSpace(configuration["InvoiceStorage:Bucket"]))
        {
            services.AddSingleton<IAmazonS3>(_ => new AmazonS3Client());
            services.AddSingleton<IInvoiceJsonWriter, S3InvoiceJsonWriter>();
        }
        else
        {
            services.AddSingleton<IInvoiceJsonWriter, InvoiceJsonWriter>();
        }

        return services;
    }
}
