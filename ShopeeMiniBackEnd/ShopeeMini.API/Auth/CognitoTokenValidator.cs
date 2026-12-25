using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using ShopeeMini.Application.Common.Exceptions;
using ShopeeMini.Application.Features.Auth.Dtos;
using ShopeeMini.Domain.Enums;

namespace ShopeeMini.API.Auth;

/// <summary>
/// Validate ID token của Cognito (dùng cho POST /api/auth/cognito/sync) và đọc thông tin user từ đó.
/// Access token ở các request thường do scheme "Cognito" của JwtBearer validate (xem AuthenticationSetup).
/// </summary>
public class CognitoTokenValidator
{
    private readonly CognitoSettings _settings;
    private readonly IConfigurationManager<OpenIdConnectConfiguration> _configurationManager;
    private readonly JsonWebTokenHandler _handler = new();

    public CognitoTokenValidator(
        IOptions<CognitoSettings> settings,
        IConfigurationManager<OpenIdConnectConfiguration> configurationManager)
    {
        _settings = settings.Value;
        _configurationManager = configurationManager;
    }

    public async Task<ExternalUserInfo> ValidateIdTokenAsync(string idToken, CancellationToken ct)
    {
        if (!_settings.IsEnabled)
        {
            throw new BadRequestException("Hệ thống chưa bật đăng nhập bằng Cognito.");
        }

        var configuration = await _configurationManager.GetConfigurationAsync(ct);
        var result = await _handler.ValidateTokenAsync(idToken, new TokenValidationParameters
        {
            ValidIssuer = _settings.Issuer,
            ValidAudience = _settings.AppClientId, // ID token có "aud" = app client id
            IssuerSigningKeys = configuration.SigningKeys,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(30)
        });

        if (!result.IsValid)
        {
            throw new UnauthorizedAppException("ID token không hợp lệ hoặc đã hết hạn.");
        }

        var identity = result.ClaimsIdentity;
        if (identity.FindFirst("token_use")?.Value != "id")
        {
            throw new UnauthorizedAppException("Cần gửi ID token, không phải access token.");
        }

        var subject = identity.FindFirst("sub")?.Value;
        var email = identity.FindFirst("email")?.Value;
        if (string.IsNullOrEmpty(subject) || string.IsNullOrEmpty(email))
        {
            throw new UnauthorizedAppException("ID token thiếu thông tin sub hoặc email.");
        }

        var groups = identity.FindAll("cognito:groups").Select(c => c.Value);
        var fullName = identity.FindFirst("name")?.Value;

        return new ExternalUserInfo(
            Subject: subject,
            Email: email,
            EmailVerified: string.Equals(identity.FindFirst("email_verified")?.Value, "true", StringComparison.OrdinalIgnoreCase),
            FullName: string.IsNullOrWhiteSpace(fullName) ? email : fullName,
            Phone: identity.FindFirst("phone_number")?.Value,
            Role: groups.Contains(_settings.AdminGroup) ? UserRole.Admin : UserRole.User);
    }
}

/// <summary>
/// Nguồn khóa ký của Cognito dùng chung cho JwtBearer và <see cref="CognitoTokenValidator"/>.
/// Có JWKS trong cấu hình thì dùng cố định (Lambda không có internet), không có thì tự tải qua
/// endpoint OpenID Connect discovery của user pool (chạy local).
/// </summary>
public static class CognitoKeySource
{
    public static IConfigurationManager<OpenIdConnectConfiguration> Create(CognitoSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.Jwks))
        {
            var configuration = new OpenIdConnectConfiguration { Issuer = settings.Issuer };
            foreach (var key in new JsonWebKeySet(settings.Jwks).GetSigningKeys())
            {
                configuration.SigningKeys.Add(key);
            }

            return new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
        }

        return new ConfigurationManager<OpenIdConnectConfiguration>(
            $"{settings.Issuer}/.well-known/openid-configuration",
            new OpenIdConnectConfigurationRetriever(),
            new HttpDocumentRetriever { RequireHttps = true });
    }
}
