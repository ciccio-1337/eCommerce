using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using eCommerce.Backoffice.Shared.Model.Security;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Logging;

namespace eCommerce.Storefront.UI.Web.MVC.Infrastructure
{
    /// <summary>
    /// Validates the antiforgery token on state-changing MVC requests. Unlike the
    /// framework's <see cref="AutoValidateAntiforgeryTokenAttribute"/>, a failed
    /// validation is marked with a response header so the backoffice client can
    /// distinguish a rejected token from a controller business 400, including when
    /// <c>[ApiController]</c> renders both as a 400 ProblemDetails body.
    /// </summary>
    public sealed class AntiforgeryValidationFilter(
        IAntiforgery antiforgery,
        ILogger<AntiforgeryValidationFilter> logger) : IAsyncAuthorizationFilter, IOrderedFilter, IAntiforgeryPolicy
    {
        // Match the framework's AutoValidateAntiforgeryTokenAttribute /
        // ValidateAntiForgeryTokenAttribute order so authentication and login
        // authorization filters can challenge/redirect before token validation.
        public const int ExecutionOrder = 1000;

        public int Order => ExecutionOrder;

        public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
        {
            if (!ShouldValidate(context))
            {
                return;
            }

            try
            {
                await antiforgery.ValidateRequestAsync(context.HttpContext);
            }
            catch (AntiforgeryValidationException ex)
            {
                logger.LogWarning(ex, "Antiforgery token validation failed.");

                context.HttpContext.Response.Headers[AntiforgeryProtocol.FailureHeaderName] = "true";
                context.Result = new AntiforgeryValidationFailedResult();
            }
        }

        private static bool ShouldValidate(AuthorizationFilterContext context)
        {
            if (context.Filters.Any(filter => filter is IgnoreAntiforgeryTokenAttribute))
            {
                return false;
            }

            var method = context.HttpContext.Request.Method;

            return !HttpMethods.IsGet(method)
                && !HttpMethods.IsHead(method)
                && !HttpMethods.IsOptions(method)
                && !HttpMethods.IsTrace(method);
        }
    }
}
