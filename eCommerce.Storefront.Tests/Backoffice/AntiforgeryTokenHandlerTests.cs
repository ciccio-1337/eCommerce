using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using eCommerce.Backoffice.Client.Services.Implementations;
using eCommerce.Backoffice.Client.Services.Interfaces;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace eCommerce.Storefront.Tests.Backoffice
{
    [TestClass]
    public class AntiforgeryTokenHandlerTests
    {
        [TestMethod]
        public async Task SendAsync_WithBodilessBadRequest_InvalidatesTheToken()
        {
            // MVC answers a failed antiforgery check with a bodiless 400.
            var tokenSource = new StubTokenSource();
            var stub = new StubHandler(() => new HttpResponseMessage(HttpStatusCode.BadRequest));

            using var handler = new AntiforgeryTokenHandler(tokenSource, stub);
            using var client = new HttpClient(handler);

            await client.PostAsync("https://backoffice.test/api/accounts", new StringContent("{}"));

            Assert.AreEqual(1, tokenSource.InvalidateCount);
        }

        [TestMethod]
        public async Task SendAsync_WithBusinessBadRequest_KeepsTheToken()
        {
            // Deleting the last administrator, a wrong step-up password, or a database
            // conflict all return a body; the token is still valid and must be kept.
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
    }
}
