using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using ShopeeMini.Application.Common.Models;
using ShopeeMini.Application.Features.Auth;
using ShopeeMini.Application.Features.Auth.Dtos;
using ShopeeMini.Domain.Enums;

namespace ShopeeMini.API.Auth;

/// <summary>
/// Đăng ký xác thực với 2 loại token chạy song song trong giai đoạn chuyển sang Cognito:
/// - "Legacy": JWT HS256 do chính backend phát hành (AuthController login/register/refresh).
/// - "Cognito": access token RS256 của Cognito User Pool.
/// Scheme mặc định "Bearer" chỉ là bộ chọn: đọc claim "iss" của token rồi chuyển sang đúng scheme.
/// Khi bỏ hẳn luồng cũ, xóa scheme Legacy và cho "Cognito" làm scheme mặc định.
/// </summary>
public static class AuthenticationSetup
{
    public const string SelectorScheme = JwtBearerDefaults.AuthenticationScheme; // "Bearer"
    public const string LegacyScheme = "Legacy";
    public const string CognitoScheme = "Cognito";

    /// <summary>Tên claim chứa group Cognito, dùng làm RoleClaimType cho [Authorize(Roles = ...)].</summary>
    public const string GroupsClaim = "cognito:groups";

    public static IServiceCollection AddShopeeMiniAuthentication(this IServiceCollection services, IConfiguration configuration)
    {
        var jwtSettings = configuration.GetSection(JwtSettings.SectionName).Get<JwtSettings>()
            ?? throw new InvalidOperationException("Missing 'Jwt' configuration section.");

        var cognito = configuration.GetSection(CognitoSettings.SectionName).Get<CognitoSettings>() ?? new CognitoSettings();
        services.Configure<CognitoSettings>(configuration.GetSection(CognitoSettings.SectionName));

        var keySource = CognitoKeySource.Create(cognito);
        services.AddSingleton(keySource);
        services.AddSingleton<CognitoTokenValidator>();
        services.AddMemoryCache();

        var tokenHandler = new JsonWebTokenHandler();

        var authentication = services.AddAuthentication(SelectorScheme)
            .AddPolicyScheme(SelectorScheme, "Legacy JWT hoặc Cognito", options =>
            {
                options.ForwardDefaultSelector = context =>
                {
                    if (!cognito.IsEnabled)
                    {
                        return LegacyScheme;
                    }

                    var header = context.Request.Headers.Authorization.ToString();
                    if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                    {
                        return LegacyScheme;
                    }

                    // Chỉ đọc "iss" để chọn scheme, chưa tin token. Scheme được chọn mới validate chữ ký.
                    var token = header["Bearer ".Length..].Trim();
                    return tokenHandler.CanReadToken(token) && tokenHandler.ReadJsonWebToken(token).Issuer == cognito.Issuer
                        ? CognitoScheme
                        : LegacyScheme;
                };
            })
            .AddJwtBearer(LegacyScheme, options =>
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

        if (cognito.IsEnabled)
        {
            authentication.AddJwtBearer(CognitoScheme, options => ConfigureCognito(options, cognito, keySource));
        }

        return services;
    }

    private static void ConfigureCognito(
        JwtBearerOptions options,
        CognitoSettings cognito,
        IConfigurationManager<OpenIdConnectConfiguration> keySource)
    {
        // Giữ nguyên tên claim gốc. Nếu để mặc định, "sub" (một UUID) bị map sang NameIdentifier
        // và CurrentUserService/IdempotencyFilter sẽ không parse được long UserId.
        options.MapInboundClaims = false;
        options.ConfigurationManager = keySource;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = cognito.Issuer,
            // Access token của Cognito không có "aud"; client_id được kiểm tra trong OnTokenValidated.
            ValidateAudience = false,
            ValidateIssuerSigningKey = true,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(30),
            RoleClaimType = GroupsClaim,
            NameClaimType = "username"
        };

        options.Events = new JwtBearerEvents
        {
            OnTokenValidated = async context =>
            {
                var identity = (ClaimsIdentity)context.Principal!.Identity!;

                if (identity.FindFirst("token_use")?.Value != "access" ||
                    identity.FindFirst("client_id")?.Value != cognito.AppClientId)
                {
                    context.Fail("Token không hợp lệ cho ứng dụng này.");
                    return;
                }

                var subject = identity.FindFirst("sub")?.Value;
                if (string.IsNullOrEmpty(subject))
                {
                    context.Fail("Token thiếu claim sub.");
                    return;
                }

                var status = await GetUserStatusAsync(context.HttpContext, cognito, subject);
                if (status is null)
                {
                    context.Fail("Tài khoản chưa được đồng bộ, vui lòng đăng nhập lại.");
                    return;
                }

                if (!status.IsActive)
                {
                    context.Fail("Tài khoản đã bị khóa.");
                    return;
                }

                // Gắn id nghiệp vụ (long) vào claim NameIdentifier để code cũ dùng được ngay.
                identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, status.UserId.ToString()));

                // User không thuộc group nào được coi là vai trò User.
                if (identity.FindFirst(GroupsClaim) is null)
                {
                    identity.AddClaim(new Claim(GroupsClaim, nameof(UserRole.User)));
                }
            },

            // Trả 401 theo envelope chuẩn { success, data, message, errors } kèm lý do bằng tiếng Việt.
            OnChallenge = async context =>
            {
                context.HandleResponse();
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.ContentType = "application/json";

                var message = context.AuthenticateFailure switch
                {
                    null => "Bạn cần đăng nhập để thực hiện thao tác này.",
                    SecurityTokenExpiredException => "Phiên đăng nhập đã hết hạn.",
                    SecurityTokenException => "Token không hợp lệ.",
                    var failure => failure.Message
                };

                await context.Response.WriteAsync(JsonSerializer.Serialize(
                    ApiResponse.Fail(message),
                    new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            }
        };
    }

    private static async Task<ExternalUserStatus?> GetUserStatusAsync(HttpContext httpContext, CognitoSettings cognito, string subject)
    {
        var cache = httpContext.RequestServices.GetRequiredService<IMemoryCache>();
        var cacheKey = $"cognito-user:{subject}";
        if (cache.TryGetValue(cacheKey, out ExternalUserStatus? cached))
        {
            return cached;
        }

        var authService = httpContext.RequestServices.GetRequiredService<IAuthService>();
        var status = await authService.GetExternalUserStatusAsync(subject, httpContext.RequestAborted);

        // Không cache trường hợp chưa có user, để ngay sau khi sync xong request tiếp theo chạy được.
        if (status is not null)
        {
            cache.Set(cacheKey, status, TimeSpan.FromSeconds(cognito.UserCacheSeconds));
        }

        return status;
    }

    /// <summary>Xóa cache sau khi sync, để thay đổi (khóa tài khoản, liên kết mới) có hiệu lực ngay.</summary>
    public static void EvictUserCache(IMemoryCache cache, string subject) => cache.Remove($"cognito-user:{subject}");
}
