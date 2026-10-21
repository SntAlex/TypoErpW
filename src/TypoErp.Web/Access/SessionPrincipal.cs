using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.Cookies;
using TypoErp.Application.Access;

namespace TypoErp.Web.Access;

public static class SessionPrincipal
{
    private const string StampClaim = "typoerp:security-stamp";
    private const string ExpiryClaim = "typoerp:expires";

    public static ClaimsPrincipal Create(EmployeeSession session, DateTimeOffset expiresAt) =>
        new(
            new ClaimsIdentity(
                [
                    new(ClaimTypes.NameIdentifier, session.EmployeeId.ToString()),
                    new(ClaimTypes.Name, session.Login),
                    new(StampClaim, session.SecurityStamp),
                    new(
                        ExpiryClaim,
                        expiresAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)
                    ),
                ],
                CookieAuthenticationDefaults.AuthenticationScheme
            )
        );

    public static AccessSession? GetAccessSession(ClaimsPrincipal principal)
    {
        if (
            principal.Identity?.IsAuthenticated != true
            || !Guid.TryParse(
                principal.FindFirstValue(ClaimTypes.NameIdentifier),
                out var employeeId
            )
            || principal.FindFirstValue(StampClaim) is not { Length: > 0 } stamp
            || !long.TryParse(principal.FindFirstValue(ExpiryClaim), out var expiry)
            || expiry < DateTimeOffset.MinValue.ToUnixTimeSeconds()
            || expiry > DateTimeOffset.MaxValue.ToUnixTimeSeconds()
        )
            return null;
        return new(employeeId, stamp, DateTimeOffset.FromUnixTimeSeconds(expiry));
    }

    public static async Task<bool> IsValidAsync(
        ClaimsPrincipal principal,
        IEmployeeAuthentication authentication,
        CancellationToken cancellationToken = default
    ) =>
        GetAccessSession(principal) is { } session
        && session.ExpiresAt > DateTimeOffset.UtcNow
        && await authentication.IsSessionValidAsync(
            session.EmployeeId,
            session.SecurityStamp,
            cancellationToken
        );
}
