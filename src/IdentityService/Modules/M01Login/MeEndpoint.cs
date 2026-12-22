using IdentityService.Modules.M00Transversal.Auth;
using Microsoft.AspNetCore.Http;

namespace IdentityService.Modules.M01Login;

// EP-11 (QW-02): projeção pura das claims já validadas pelo middleware. Sem BD, sem cache.
public static class MeEndpoint
{
    public static IResult Handle(HttpContext httpContext, IAuthContext authContext)
    {
        httpContext.Response.Headers.CacheControl = "no-store";
        httpContext.Response.Headers.Pragma = "no-cache";

        return Results.Ok(new
        {
            sub = authContext.UserId!.Value.ToString("D"),
            platform_role = authContext.PlatformRole!.Value.ToString(),
            jti = authContext.Jti,
            iat = authContext.Iat,
            exp = authContext.Exp
        });
    }
}
