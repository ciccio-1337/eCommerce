namespace eCommerce.Backoffice.Shared.Model.Security
{
    /// <summary>
    /// Wire-level contract shared by the backoffice server and client for
    /// antiforgery validation outcomes.
    /// </summary>
    public static class AntiforgeryProtocol
    {
        /// <summary>
        /// Response header set by the server when MVC rejected a request because
        /// its antiforgery token was missing or stale. The client cannot rely on
        /// the status/body shape alone: <c>[ApiController]</c> maps the failure to
        /// a 400 <c>ProblemDetails</c> response, which looks like a business 400.
        /// </summary>
        public const string FailureHeaderName = "X-Antiforgery-Validation-Failed";
    }
}
