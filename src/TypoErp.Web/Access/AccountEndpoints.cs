using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Options;
using TypoErp.Application.Access;

namespace TypoErp.Web.Access;

public static class AccountEndpoints
{
    public static void MapAccountEndpoints(this WebApplication app)
    {
        app.MapPost(
                "/account/sign-in",
                async (
                    HttpContext context,
                    IAntiforgery antiforgery,
                    IEmployeeAuthentication authentication,
                    IOptionsMonitor<CookieAuthenticationOptions> options
                ) =>
                {
                    if (!await ValidateFormAsync(context, antiforgery))
                        return Results.BadRequest(
                            "Не удалось проверить форму. Обновите страницу и повторите вход."
                        );
                    var form = await context.Request.ReadFormAsync(context.RequestAborted);
                    var session = await authentication.AuthenticateAsync(
                        form["login"].ToString(),
                        form["password"].ToString(),
                        context.RequestAborted
                    );
                    if (session is null)
                        return Results.LocalRedirect("/account/login?error=invalid");

                    var expiresAt = DateTimeOffset.UtcNow.Add(
                        options
                            .Get(CookieAuthenticationDefaults.AuthenticationScheme)
                            .ExpireTimeSpan
                    );
                    await context.SignInAsync(
                        CookieAuthenticationDefaults.AuthenticationScheme,
                        SessionPrincipal.Create(session, expiresAt),
                        new AuthenticationProperties
                        {
                            IsPersistent = false,
                            ExpiresUtc = expiresAt,
                        }
                    );
                    return Results.LocalRedirect("/");
                }
            )
            .AllowAnonymous();

        app.MapPost(
                "/account/logout",
                async (
                    HttpContext context,
                    IAntiforgery antiforgery,
                    IEmployeeAuthentication authentication
                ) =>
                {
                    if (!await ValidateFormAsync(context, antiforgery))
                        return Results.BadRequest(
                            "Не удалось проверить форму. Обновите страницу и повторите выход."
                        );
                    await authentication.RecordSignOutAsync(
                        Guid.Parse(context.User.FindFirstValue(ClaimTypes.NameIdentifier)!),
                        context.RequestAborted
                    );
                    await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                    return Results.LocalRedirect("/account/login");
                }
            )
            .RequireAuthorization();
    }

    private static async Task<bool> ValidateFormAsync(HttpContext context, IAntiforgery antiforgery)
    {
        if (!context.Request.HasFormContentType)
            return false;
        try
        {
            await antiforgery.ValidateRequestAsync(context);
            return true;
        }
        catch (AntiforgeryValidationException)
        {
            return false;
        }
    }
}
