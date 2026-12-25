using ShopeeMini.Domain.Enums;

namespace ShopeeMini.Application.Features.Auth.Dtos;

public record RegisterRequestDto(string Email, string Password, string FullName, string? Phone);

public record LoginRequestDto(string Email, string Password);

public record RefreshTokenRequestDto(string RefreshToken);

public record ChangePasswordRequestDto(string CurrentPassword, string NewPassword);

public record AuthResultDto(
    long UserId,
    string Email,
    string FullName,
    string Role,
    string AccessToken,
    DateTime AccessTokenExpiresAt,
    string RefreshToken,
    DateTime RefreshTokenExpiresAt);

public record UserProfileDto(
    long Id,
    string Email,
    string FullName,
    string? Phone,
    string Role,
    DateTime CreatedAt);

/// <summary>Body của POST /api/auth/cognito/sync: ID token Cognito vừa nhận sau khi đăng nhập.</summary>
public record CognitoSyncRequestDto(string IdToken);

/// <summary>
/// Thông tin user lấy từ nhà cung cấp định danh bên ngoài (Cognito), đã được tầng API xác thực chữ ký.
/// </summary>
public record ExternalUserInfo(
    string Subject,
    string Email,
    bool EmailVerified,
    string FullName,
    string? Phone,
    UserRole Role);

/// <summary>Kết quả tra user theo Cognito sub, dùng khi validate mỗi request.</summary>
public record ExternalUserStatus(long UserId, bool IsActive);
