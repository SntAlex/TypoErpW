using Microsoft.AspNetCore.Authorization;
using TypoErp.Application.Access;

namespace TypoErp.Web.Access;

public sealed record EmployeePermissionRequirement(EmployeePermission Permission)
    : IAuthorizationRequirement;

public sealed class EmployeePermissionHandler(IEmployeeAccess access)
    : AuthorizationHandler<EmployeePermissionRequirement>
{
    protected override async Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        EmployeePermissionRequirement requirement
    )
    {
        // Authentication challenges must work before a business-access check, even without a database.
        if (context.User.Identity?.IsAuthenticated != true)
            return;
        if (
            await access.CheckAsync(
                SessionPrincipal.GetAccessSession(context.User),
                requirement.Permission
            )
        )
            context.Succeed(requirement);
    }
}
