using System.Security.Cryptography;
using System.Text;
using FinanceControl.Bff.Auth;
using FinanceControl.Bff.Persistence;
using FinanceControl.Bff.Provisioning;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace FinanceControl.Bff.Endpoints;

public static class QaAccessEndpoints
{
    public static RouteGroupBuilder MapQaAccessEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/auth/qa-access", LandingPage).AllowAnonymous()
            .ExcludeFromDescription().RequireRateLimiting("auth-sensitive");
        group.MapPost("/auth/qa-access/claim", Claim).AllowAnonymous()
            .ExcludeFromDescription().RequireRateLimiting("auth-sensitive");
        return group;
    }

    private static async Task<IResult> LandingPage(HttpContext context, QaProvisioner provisioner)
    {
        SetPrivateHeaders(context);
        if (!context.Request.IsHttps || !await provisioner.CanLandAsync(context.RequestAborted))
            return Results.NotFound();
        if (context.Request.Query.TryGetValue("ngsw-bypass", out var bypass) && bypass.Count == 1 && bypass[0] == "true")
            context.Response.Headers["X-QA-Worker-Bypass"] = "true";
        // HTML parsing normalizes line endings before checking the inline script's CSP hash.
        var script = ClaimScript.ReplaceLineEndings("\n");
        var scriptHash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(script)));
        context.Response.Headers["Content-Security-Policy"] =
            $"default-src 'none'; script-src 'sha256-{scriptHash}'; connect-src 'self'; base-uri 'none'; frame-ancestors 'none'; form-action 'none'";
        return Results.Content("<!doctype html><html lang=\"pt-BR\"><head>" +
            "<meta charset=\"utf-8\"><meta name=\"referrer\" content=\"no-referrer\">" +
            "<title>Convite QA</title></head><body><h1>Acesso de teste QA</h1>" +
            "<p id=\"status\">Confirme para validar esta caixa e entrar na conta QA.</p>" +
            "<button type=\"button\" id=\"claim\" disabled>Confirmar acesso QA</button>" +
            $"<script>{script}</script></body></html>", "text/html; charset=utf-8");
    }

    private static async Task<IResult> Claim(QaAccessRequest request, HttpContext context,
        QaProvisioner provisioner, BffDbContext dbContext, TokenService tokenService,
        RefreshTokenService refreshTokenService, IOptions<AuthSessionOptions> sessionOptions,
        TimeProvider timeProvider)
    {
        SetPrivateHeaders(context);
        if (!provisioner.CanClaim(request.UserId))
        {
            provisioner.Audit("unbound", "browser", "claim-refused");
            return InvalidInvitation();
        }
        var publicBaseUrl = new Uri(context.RequestServices
            .GetRequiredService<IOptions<QaProvisioningOptions>>().Value.PublicBaseUrl.Trim().TrimEnd('/'));
        if (!context.Request.IsHttps ||
            context.Request.Headers.Origin.ToString() != publicBaseUrl.GetLeftPart(UriPartial.Authority))
        {
            provisioner.Audit("unbound", "browser", "claim-refused");
            return InvalidInvitation();
        }

        try
        {
            await using var transaction = dbContext.Database.IsRelational()
                ? await dbContext.Database.BeginTransactionAsync(context.RequestAborted)
                : null;
            var user = await provisioner.ConsumeAsync(request.UserId, request.Token);
            if (user is null)
            {
                provisioner.Audit("unbound", "browser", "claim-refused");
                return InvalidInvitation();
            }
            var response = await AuthEndpoints.CreateSessionResponse(context, user, dbContext,
                tokenService, refreshTokenService, sessionOptions.Value, timeProvider.GetUtcNow());
            if (!provisioner.CanClaim(request.UserId))
            {
                context.Response.Headers.Remove("Set-Cookie");
                return InvalidInvitation();
            }
            if (transaction is not null) await transaction.CommitAsync(context.RequestAborted);
            provisioner.Audit(user.Id.ToString("N"), "browser", "consumed");
            return response;
        }
        catch
        {
            context.Response.Headers.Remove("Set-Cookie");
            provisioner.Audit(request.UserId.ToString("N"), "browser", "claim-failed");
            return Results.Problem(statusCode: 500, title: "QA invitation confirmation failed");
        }
    }

    private static IResult InvalidInvitation() => Results.Problem(statusCode: 400,
        title: "Invalid or expired invitation",
        detail: "This invitation is invalid, expired, or has already been used.");

    private static void SetPrivateHeaders(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    }

    // The bearer capability stays in the fragment until it is removed from browser history.
    // GET never consumes it. Only an explicit button click posts it in the request body.
    private const string ClaimScript = """
        const fields = new URLSearchParams(location.hash.slice(1));
        const userId = fields.get('userId');
        const token = fields.get('token');
        history.replaceState(null, '', location.pathname);
        const button = document.getElementById('claim');
        const status = document.getElementById('status');
        button.disabled = !(userId && token && token.length === 43);
        button.addEventListener('click', async () => {
            button.disabled = true;
            try {
                const response = await fetch('/api/v1/auth/qa-access/claim', {
                    method: 'POST', credentials: 'same-origin',
                    headers: {'Content-Type': 'application/json'},
                    body: JSON.stringify({userId, token})
                });
                if (!response.ok) throw new Error('rejected');
                location.replace('/dashboard');
            } catch {
                status.textContent = 'Acesso não concluído. Reconcilie a sessão antes de tentar novamente.';
            }
        });
        """;
}

public sealed record QaAccessRequest(Guid UserId, string Token);
