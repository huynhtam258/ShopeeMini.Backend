using System.Security.Claims;
using ShopeeMini.Application.Interfaces;
using ShopeeMini.Domain.Enums;

namespace ShopeeMini.API.Auth;

public class CurrentUserService : ICurrentUserService
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public CurrentUserService(IHttpContextAccessor httpContextAccessor) => _httpContextAccessor = httpContextAccessor;

    private ClaimsPrincipal? User => _httpContextAccessor.HttpContext?.User;

    public bool IsAuthenticated => User?.Identity?.IsAuthenticated == true;

    public long? UserId
    {
        get
        {
            var value = User?.FindFirstValue(ClaimTypes.NameIdentifier) ?? User?.FindFirstValue("sub");
            return long.TryParse(value, out var id) ? id : null;
        }
    }

    // Dùng IsInRole thay vì đọc ClaimTypes.Role: token cũ để role ở ClaimTypes.Role, còn token Cognito
    // để ở "cognito:groups". Mỗi scheme khai báo RoleClaimType riêng nên IsInRole đúng cho cả hai.
    public UserRole? Role
    {
        get
        {
            if (!IsAuthenticated) return null;
            if (User!.IsInRole(nameof(UserRole.Admin))) return UserRole.Admin;
            if (User.IsInRole(nameof(UserRole.User))) return UserRole.User;
            return null;
        }
    }
}
