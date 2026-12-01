using System.Text;
using System.Threading.RateLimiting;
using Amazon.Lambda.AspNetCoreServer.Hosting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using Serilog;
using ShopeeMini.API.Auth;
using ShopeeMini.API.Filters;
using ShopeeMini.API.Middleware;
using ShopeeMini.Application;
using ShopeeMini.Application.Common.Models;
using ShopeeMini.Application.Interfaces;
using ShopeeMini.Infrastructure;
using ShopeeMini.Infrastructure.Persistence;
using ShopeeMini.Infrastructure.Persistence.Seed;

// "dotnet run -- --migrate-only": chỉ chạy migration + seed rồi thoát (dùng để migrate RDS từ máy local).
var migrateOnly = args.Contains("--migrate-only");
var builder = WebApplication.CreateBuilder(args.Where(a => a != "--migrate-only").ToArray());

// Lambda luôn đặt biến AWS_LAMBDA_FUNCTION_NAME; chạy local thì biến này không có.
var isLambda = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AWS_LAMBDA_FUNCTION_NAME"));

// ---------- Serilog ----------
builder.Host.UseSerilog((context, services, configuration) =>
{
    configuration
        .MinimumLevel.Information()
        .MinimumLevel.Override("Microsoft.AspNetCore", Serilog.Events.LogEventLevel.Warning)
        .MinimumLevel.Override("Microsoft.EntityFrameworkCore", Serilog.Events.LogEventLevel.Warning)
        .Enrich.FromLogContext()
        .Enrich.WithMachineName()
        .Enrich.WithEnvironmentName()
        .WriteTo.Console(outputTemplate:
            "[{Timestamp:HH:mm:ss} {Level:u3}] [{CorrelationId}] {SourceContext}: {Message:lj}{NewLine}{Exception}");

    // Trên Lambda, ổ đĩa chỉ đọc (trừ /tmp) và log console tự đi vào CloudWatch, nên chỉ ghi file khi chạy local.
    if (!isLambda)
    {
        configuration.WriteTo.File(
            context.Configuration["Serilog:FilePath"] ?? "Logs/log-.txt",
            rollingInterval: RollingInterval.Day,
            retainedFileCountLimit: 14,
            outputTemplate:
            "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] [{CorrelationId}] {SourceContext}: {Message:lj}{NewLine}{Exception}");
    }
});

// ---------- AWS Lambda ----------
// Khi chạy trên Lambda, API Gateway (REST API) chuyển request vào ASP.NET Core qua adapter này.
// Khi chạy local (dotnet run), lời gọi này không làm gì, Kestrel vẫn chạy như bình thường.
builder.Services.AddAWSLambdaHosting(LambdaEventSource.RestApi);

// ---------- Layers ----------
builder.Services.AddApplication();
builder.Services.AddInfrastructure(builder.Configuration);

// ---------- HTTP context / current user ----------
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentUserService, CurrentUserService>();

// ---------- MVC + filters ----------
builder.Services.AddScoped<ValidationFilter>();
builder.Services.AddScoped<IdempotencyFilter>();
builder.Services.AddControllers(options =>
{
    options.Filters.Add<ValidationFilter>();
});
builder.Services.AddEndpointsApiExplorer();

// ---------- Swagger (with JWT bearer support) ----------
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo { Title = "ShopeeMini API", Version = "v1" });
    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = ParameterLocation.Header,
        Description = "Nhập JWT access token (không cần tiền tố 'Bearer ')."
    });
    c.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme { Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" } },
            Array.Empty<string>()
        }
    });
});

// ---------- JWT Authentication ----------
var jwtSettings = builder.Configuration.GetSection(JwtSettings.SectionName).Get<JwtSettings>()
    ?? throw new InvalidOperationException("Missing 'Jwt' configuration section.");

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwtSettings.Issuer,
            ValidateAudience = true,
            ValidAudience = jwtSettings.Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Convert.FromBase64String(jwtSettings.SigningKey)),
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(30)
        };
    });

builder.Services.AddAuthorization();

// ---------- CORS ----------
var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? Array.Empty<string>();
const string CorsPolicyName = "ShopeeMiniCors";
builder.Services.AddCors(options =>
{
    options.AddPolicy(CorsPolicyName, policy =>
    {
        if (allowedOrigins.Length > 0)
        {
            policy.WithOrigins(allowedOrigins).AllowAnyHeader().AllowAnyMethod().AllowCredentials();
        }
        else
        {
            policy.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod();
        }
    });
});

// ---------- Rate limiting (native .NET, per client IP) ----------
var permitLimit = builder.Configuration.GetValue<int?>("RateLimiting:PermitLimit") ?? 100;
var windowSeconds = builder.Configuration.GetValue<int?>("RateLimiting:WindowSeconds") ?? 60;
var queueLimit = builder.Configuration.GetValue<int?>("RateLimiting:QueueLimit") ?? 0;

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
    {
        var partitionKey = GetClientIp(httpContext);
        return RateLimitPartition.GetFixedWindowLimiter(partitionKey, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = permitLimit,
            Window = TimeSpan.FromSeconds(windowSeconds),
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            QueueLimit = queueLimit
        });
    });

    options.OnRejected = async (context, ct) =>
    {
        context.HttpContext.Response.ContentType = "application/json";
        await context.HttpContext.Response.WriteAsync(
            System.Text.Json.JsonSerializer.Serialize(ShopeeMini.Application.Common.Models.ApiResponse.Fail(
                "Bạn đã gửi quá nhiều yêu cầu. Vui lòng thử lại sau ít phút.")), ct);
    };
});

var app = builder.Build();

// ---------- DB migration + seed ----------
// Trên Lambda đặt Database__MigrateOnStartup=false: nếu không, mỗi cold start đều chạy migrate,
// vừa chậm vừa có thể đụng nhau khi nhiều instance khởi động cùng lúc.
if (migrateOnly || builder.Configuration.GetValue("Database:MigrateOnStartup", true))
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher>();
    await DbSeeder.SeedAsync(db, hasher);
}

if (migrateOnly)
{
    app.Logger.LogInformation("Migration + seed xong, thoát (--migrate-only).");
    return;
}

// ---------- Pipeline ----------
app.UseMiddleware<CorrelationIdMiddleware>();
app.UseSerilogRequestLogging();
app.UseMiddleware<GlobalExceptionMiddleware>();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

// API Gateway / CloudFront đã chỉ nhận HTTPS, nên trên Lambda không cần redirect.
if (!isLambda)
{
    app.UseHttpsRedirection();
}

app.UseCors(CorsPolicyName);
app.UseRateLimiter();

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();

app.Run();

// IP thật của người dùng, dùng làm khóa cho rate limiter.
// - Sau CloudFront: Connection.RemoteIpAddress là IP của edge CloudFront, nên đọc header
//   CloudFront-Viewer-Address (dạng "ip:port", do CloudFront gắn nên client không giả mạo được).
// - Gọi thẳng API Gateway hoặc chạy local: RemoteIpAddress đã là IP người dùng.
static string GetClientIp(HttpContext httpContext)
{
    var viewerAddress = httpContext.Request.Headers["CloudFront-Viewer-Address"].ToString();
    if (!string.IsNullOrEmpty(viewerAddress))
    {
        var lastColon = viewerAddress.LastIndexOf(':');
        return lastColon > 0 ? viewerAddress[..lastColon] : viewerAddress;
    }

    return httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
}
