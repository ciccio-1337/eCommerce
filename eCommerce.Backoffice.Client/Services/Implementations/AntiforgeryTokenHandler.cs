using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using eCommerce.Backoffice.Client.Services.Interfaces;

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

            // Only a rejected token is stale. MVC answers a failed antiforgery check
            // with a bodiless 400; the controllers' business 400s (last administrator,
            // wrong step-up password, database conflict) carry a body and their token
            // is still valid, so it must not be thrown away.
            if (IsAntiforgeryFailure(response))
            {
                _tokenSource.Invalidate();
            }

            return response;
        }

        private static bool IsAntiforgeryFailure(HttpResponseMessage response)
        {
            return response.StatusCode == HttpStatusCode.BadRequest
                && response.Content.Headers.ContentLength.GetValueOrDefault() == 0;
        }
    }
}
