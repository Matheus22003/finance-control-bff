using FinanceControl.Bff.Email;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace FinanceControl.Bff.Errors;

internal sealed class EmailDispatchExceptionHandler(IProblemDetailsService problemDetailsService) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception,
        CancellationToken cancellationToken)
    {
        if (exception is not (EmailDispatchPausedException or EmailDeliveryUncertainException)) return false;
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await problemDetailsService.WriteAsync(new ProblemDetailsContext
        {
            HttpContext = context,
            ProblemDetails = new ProblemDetails
            {
                Status = StatusCodes.Status503ServiceUnavailable,
                Title = "Email delivery unavailable",
                Detail = "Email delivery is temporarily unavailable. Do not automatically repeat this request."
            }
        });
        return true;
    }
}
