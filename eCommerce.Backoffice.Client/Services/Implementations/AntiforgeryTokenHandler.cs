using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using eCommerce.Backoffice.Client.Services.Interfaces;
using eCommerce.Backoffice.Shared.Model.Security;

namespace eCommerce.Backoffice.Client.Services.Implementations
{
    /// <summary>
    /// Sends the antiforgery request token on every state-changing request made
    /// through the shared <see cref="HttpClient"/>.
    /// </summary>
    public sealed class AntiforgeryTokenHandler : DelegatingHandler
    {
        private const string HeaderName = "RequestVerificationToken";

        private readonly IAntiforgeryTokenSource _tokenSource;

        public AntiforgeryTokenHandler(IAntiforgeryTokenSource tokenSource)
            : this(tokenSource, new HttpClientHandler())
        {
        }

        // Allows tests (and a future custom transport) to supply the inner handler.
        public AntiforgeryTokenHandler(IAntiforgeryTokenSource tokenSource, HttpMessageHandler innerHandler)
            : base(innerHandler)
        {
            _tokenSource = tokenSource;
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Get
                && request.Method != HttpMethod.Head
                && request.Method != HttpMethod.Options)
            {
                var token = await _tokenSource.GetTokenAsync();

                request.Headers.Remove(HeaderName);
                request.Headers.TryAddWithoutValidation(HeaderName, token);
            }

            var response = await base.SendAsync(request, cancellationToken);

            // A rejected token is signalled explicitly by the server. Do not infer
            // it from the body/Content-Length: [ApiController] renders both
            // antiforgery failures and business rejections as a 400 ProblemDetails
            // body, and chunked/HTTP2 responses have no Content-Length header.
            if (IsAntiforgeryFailure(response))
            {
                _tokenSource.Invalidate();
            }

            return response;
        }

        private static bool IsAntiforgeryFailure(HttpResponseMessage response)
        {
            return response.StatusCode == HttpStatusCode.BadRequest
                && response.Headers.TryGetValues(AntiforgeryProtocol.FailureHeaderName, out _);
        }
    }
}
