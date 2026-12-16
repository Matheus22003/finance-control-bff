using System.Net;

namespace FinanceControl.Bff.Email;

public static class EmailDispatchEndpoints
{
    public const string StatusPath = "/internal/operations/email-dispatch";

    public static bool IsLocalPeer(HttpContext context) =>
        context.Connection.RemoteIpAddress is { } address && IPAddress.IsLoopback(address);

    // This middleware must run BEFORE forwarded headers and HTTPS redirection.
    // Never trust X-Forwarded-For to authorize the private control-plane route.
    public static async Task HandleStatusAsync(HttpContext context, RequestDelegate next)
    {
        if (context.Request.Path != StatusPath)
        {
            await next(context);
            return;
        }
        if (!HttpMethods.IsGet(context.Request.Method) || !IsLocalPeer(context))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.WriteAsJsonAsync(
            context.RequestServices.GetRequiredService<EmailDispatchController>().GetStatus());
    }
}
