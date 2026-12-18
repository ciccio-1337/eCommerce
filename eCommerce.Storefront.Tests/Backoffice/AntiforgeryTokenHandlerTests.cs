using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using eCommerce.Backoffice.Client.Services.Implementations;
using eCommerce.Backoffice.Client.Services.Interfaces;
using eCommerce.Backoffice.Shared.Model.Security;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace eCommerce.Storefront.Tests.Backoffice
{
    [TestClass]
    public class AntiforgeryTokenHandlerTests
    {
        [TestMethod]
        public async Task SendAsync_WithAntiforgeryFailureSignal_InvalidatesTheToken()
        {
            // [ApiController] renders an antiforgery rejection as a 400 ProblemDetails
            // body and the server marks it with the failure header.
            var tokenSource = new StubTokenSource();
            var stub = new StubHandler(() =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(
                        "{\"title\":\"Bad Request\",\"status\":400}",
                        Encoding.UTF8,
                        "application/problem+json")
                };
                response.Headers.Add(AntiforgeryProtocol.FailureHeaderName, "true");

                return response;
            });

            using var handler = new AntiforgeryTokenHandler(tokenSource, stub);
            using var client = new HttpClient(handler);

            await client.PostAsync("https://backoffice.test/api/accounts", new StringContent("{}"));

            Assert.AreEqual(1, tokenSource.InvalidateCount);
        }

        [TestMethod]
        public async Task SendAsync_WithBusinessBadRequest_KeepsTheToken()
        {
            // Deleting the last administrator, a wrong step-up password, or a database
            // conflict all return a 400 without the antiforgery failure signal; the
            // token is still valid and must be kept.
            var tokenSource = new StubTokenSource();
            var stub = new StubHandler(() => new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent(
                    "{\"error\":\"The last administrator account cannot be deleted.\"}",
                    Encoding.UTF8,
                    "application/json")
            });

            using var handler = new AntiforgeryTokenHandler(tokenSource, stub);
            using var client = new HttpClient(handler);

            await client.DeleteAsync("https://backoffice.test/api/accounts/user-2");

            Assert.AreEqual(0, tokenSource.InvalidateCount);
        }

        [TestMethod]
        public async Task SendAsync_WithChunkedBusinessBadRequest_KeepsTheToken()
        {
            // Real controller 400 responses are chunked/HTTP2 and therefore have no
            // Content-Length header; missing length must not be mistaken for an
            // antiforgery rejection.
            var tokenSource = new StubTokenSource();
            var stub = new StubHandler(() =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new UnknownLengthContent(
                        "{\"error\":\"The last administrator account cannot be deleted.\"}")
                };

                Assert.IsNull(response.Content.Headers.ContentLength);

                return response;
            });

            using var handler = new AntiforgeryTokenHandler(tokenSource, stub);
            using var client = new HttpClient(handler);

            await client.PostAsync("https://backoffice.test/api/accounts", new StringContent("{}"));

            Assert.AreEqual(0, tokenSource.InvalidateCount);
        }

        [TestMethod]
        public async Task SendAsync_WithSuccessfulResponse_KeepsTheToken()
        {
            var tokenSource = new StubTokenSource();
            var stub = new StubHandler(() => new HttpResponseMessage(HttpStatusCode.NoContent));

            using var handler = new AntiforgeryTokenHandler(tokenSource, stub);
            using var client = new HttpClient(handler);

            await client.PostAsync("https://backoffice.test/api/accounts", new StringContent("{}"));

            Assert.AreEqual(0, tokenSource.InvalidateCount);
        }

        [TestMethod]
        public async Task SendAsync_WithUnauthorizedResponse_KeepsTheToken()
        {
            var tokenSource = new StubTokenSource();
            var stub = new StubHandler(() => new HttpResponseMessage(HttpStatusCode.Unauthorized));

            using var handler = new AntiforgeryTokenHandler(tokenSource, stub);
            using var client = new HttpClient(handler);

            await client.PostAsync("https://backoffice.test/api/accounts", new StringContent("{}"));

            Assert.AreEqual(0, tokenSource.InvalidateCount);
        }

        [TestMethod]
        public async Task SendAsync_ForGet_DoesNotAttachAToken()
        {
            var tokenSource = new StubTokenSource();
            var stub = new StubHandler(() => new HttpResponseMessage(HttpStatusCode.OK));

            using var handler = new AntiforgeryTokenHandler(tokenSource, stub);
            using var client = new HttpClient(handler);

            await client.GetAsync("https://backoffice.test/api/accounts");

            Assert.AreEqual(0, tokenSource.GetTokenCount);
            Assert.IsFalse(stub.LastRequest.Headers.Contains("RequestVerificationToken"));
        }

        [TestMethod]
        [DataRow("POST")]
        [DataRow("PUT")]
        [DataRow("DELETE")]
        public async Task SendAsync_ForStateChangingVerbs_AttachesTheToken(string method)
        {
            var tokenSource = new StubTokenSource();
            var stub = new StubHandler(() => new HttpResponseMessage(HttpStatusCode.OK));

            using var handler = new AntiforgeryTokenHandler(tokenSource, stub);
            using var client = new HttpClient(handler);

            using var request = new HttpRequestMessage(new HttpMethod(method), "https://backoffice.test/api/accounts");
            request.Content = new StringContent("{}");

            await client.SendAsync(request);

            Assert.AreEqual(1, tokenSource.GetTokenCount);
            Assert.AreEqual("token-value", stub.LastRequest.Headers.GetValues("RequestVerificationToken").Single());
        }

        private sealed class StubTokenSource : IAntiforgeryTokenSource
        {
            public int GetTokenCount { get; private set; }

            public int InvalidateCount { get; private set; }

            public Task<string> GetTokenAsync()
            {
                GetTokenCount++;

                return Task.FromResult("token-value");
            }

            public void Invalidate()
            {
                InvalidateCount++;
            }
        }

        private sealed class StubHandler(Func<HttpResponseMessage> respond) : HttpMessageHandler
        {
            public HttpRequestMessage LastRequest { get; private set; }

            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                LastRequest = request;

                return Task.FromResult(respond());
            }
        }

        private sealed class UnknownLengthContent(string body) : HttpContent
        {
            protected override async Task SerializeToStreamAsync(Stream stream, TransportContext context)
            {
                var bytes = Encoding.UTF8.GetBytes(body);
                await stream.WriteAsync(bytes);
            }

            protected override bool TryComputeLength(out long length)
            {
                length = 0;

                return false;
            }
        }
    }
}
