namespace ShopeeMini.API.Auth;

/// <summary>
/// Cấu hình Cognito User Pool (section "Cognito"). Để trống UserPoolId thì backend chỉ chạy luồng JWT cũ.
/// </summary>
public class CognitoSettings
{
    public const string SectionName = "Cognito";

    public string Region { get; set; } = "ap-southeast-1";
    public string UserPoolId { get; set; } = string.Empty;
    public string AppClientId { get; set; } = string.Empty;

    /// <summary>
    /// Nội dung JSON của JWKS (https://cognito-idp.{region}.amazonaws.com/{poolId}/.well-known/jwks.json).
    /// Bắt buộc trên Lambda vì Lambda nằm trong VPC không có NAT nên không tự tải được.
    /// Để trống khi chạy local: backend tự tải JWKS qua internet và cache lại.
    /// </summary>
    public string? Jwks { get; set; }

    /// <summary>Tên group trong User Pool được coi là Admin.</summary>
    public string AdminGroup { get; set; } = "Admin";

    /// <summary>Thời gian cache kết quả tra "sub → UserId" để mỗi request không phải query DB.</summary>
    public int UserCacheSeconds { get; set; } = 300;

    public bool IsEnabled => !string.IsNullOrWhiteSpace(UserPoolId) && !string.IsNullOrWhiteSpace(AppClientId);

    public string Issuer => $"https://cognito-idp.{Region}.amazonaws.com/{UserPoolId}";
}
