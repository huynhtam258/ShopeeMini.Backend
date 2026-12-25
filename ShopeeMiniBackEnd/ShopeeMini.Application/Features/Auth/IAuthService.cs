using ShopeeMini.Application.Features.Auth.Dtos;

namespace ShopeeMini.Application.Features.Auth;

public interface IAuthService
{
    Task<AuthResultDto> RegisterAsync(RegisterRequestDto request, string? ipAddress, CancellationToken ct = default);
    Task<AuthResultDto> LoginAsync(LoginRequestDto request, string? ipAddress, CancellationToken ct = default);
    Task<AuthResultDto> RefreshAsync(string refreshToken, string? ipAddress, CancellationToken ct = default);
    Task LogoutAsync(string refreshToken, CancellationToken ct = default);
    Task<UserProfileDto> GetProfileAsync(long userId, CancellationToken ct = default);
    Task ChangePasswordAsync(long userId, ChangePasswordRequestDto request, CancellationToken ct = default);

    /// <summary>Tra user theo Cognito sub. Null nếu chưa có user nào được liên kết với sub này.</summary>
    Task<ExternalUserStatus?> GetExternalUserStatusAsync(string subject, CancellationToken ct = default);

    /// <summary>
    /// Tạo mới hoặc cập nhật user trong DB từ thông tin Cognito. User cũ (tạo bằng luồng JWT tự phát hành)
    /// được liên kết theo email nếu email đã được Cognito xác minh.
    /// </summary>
    Task<UserProfileDto> SyncExternalUserAsync(ExternalUserInfo info, CancellationToken ct = default);
}
