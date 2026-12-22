using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using eCommerce.Backoffice.Shared.Model.Security;
using eCommerce.Storefront.UI.Web.MVC.Infrastructure;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace eCommerce.Storefront.Tests.Backoffice
{
    [TestClass]
    public class AntiforgeryValidationFilterTests
    {
        [TestMethod]
        public void Filter_PreservesFrameworkOrderAndPolicyContract()
        {
            var filter = CreateFilter(Mock.Of<IAntiforgery>());

            Assert.IsInstanceOfType(filter, typeof(IOrderedFilter));
            Assert.IsInstanceOfType(filter, typeof(IAntiforgeryPolicy));
            Assert.AreEqual(1000, ((IOrderedFilter)filter).Order);
        }

        [TestMethod]
        public async Task OnAuthorizationAsync_WhenTokenIsRejected_SetsFailureHeaderAndResult()
        {
            var antiforgery = new Mock<IAntiforgery>();
            antiforgery
                .Setup(x => x.ValidateRequestAsync(It.IsAny<HttpContext>()))
                .ThrowsAsync(new AntiforgeryValidationException("The antiforgery token could not be decoded."));

            var context = CreateContext(HttpMethods.Post);

            await CreateFilter(antiforgery.Object).OnAuthorizationAsync(context);

            Assert.IsInstanceOfType(context.Result, typeof(AntiforgeryValidationFailedResult));
            Assert.AreEqual(
                "true",
                context.HttpContext.Response.Headers[AntiforgeryProtocol.FailureHeaderName].ToString());
        }

        [TestMethod]
        public async Task OnAuthorizationAsync_WhenTokenIsValid_DoesNotFailTheRequest()
        {
            var antiforgery = new Mock<IAntiforgery>();
            antiforgery
                .Setup(x => x.ValidateRequestAsync(It.IsAny<HttpContext>()))
                .Returns(Task.CompletedTask);

            var context = CreateContext(HttpMethods.Post);

            await CreateFilter(antiforgery.Object).OnAuthorizationAsync(context);

            Assert.IsNull(context.Result);
            Assert.IsFalse(context.HttpContext.Response.Headers.ContainsKey(AntiforgeryProtocol.FailureHeaderName));
        }

        [TestMethod]
        [DataRow("GET")]
        [DataRow("HEAD")]
        [DataRow("OPTIONS")]
        [DataRow("TRACE")]
        public async Task OnAuthorizationAsync_ForSafeMethod_SkipsValidation(string method)
        {
            var antiforgery = new Mock<IAntiforgery>();
            var context = CreateContext(method);

            await CreateFilter(antiforgery.Object).OnAuthorizationAsync(context);

            antiforgery.Verify(x => x.ValidateRequestAsync(It.IsAny<HttpContext>()), Times.Never);
            Assert.IsNull(context.Result);
            Assert.IsFalse(context.HttpContext.Response.Headers.ContainsKey(AntiforgeryProtocol.FailureHeaderName));
        }

        [TestMethod]
        public async Task OnAuthorizationAsync_WithIgnoreAntiforgeryToken_SkipsValidation()
        {
            var antiforgery = new Mock<IAntiforgery>();
            var context = CreateContext(
                HttpMethods.Post,
                new IgnoreAntiforgeryTokenAttribute());

            await CreateFilter(antiforgery.Object).OnAuthorizationAsync(context);

            antiforgery.Verify(x => x.ValidateRequestAsync(It.IsAny<HttpContext>()), Times.Never);
            Assert.IsNull(context.Result);
            Assert.IsFalse(context.HttpContext.Response.Headers.ContainsKey(AntiforgeryProtocol.FailureHeaderName));
        }

        private static AntiforgeryValidationFilter CreateFilter(IAntiforgery antiforgery)
        {
            return new AntiforgeryValidationFilter(
                antiforgery,
                Mock.Of<ILogger<AntiforgeryValidationFilter>>());
        }

        private static AuthorizationFilterContext CreateContext(
            string method,
            params IFilterMetadata[] filters)
        {
            var httpContext = new DefaultHttpContext();
            httpContext.Request.Method = method;

            var actionContext = new ActionContext(
                httpContext,
                new RouteData(),
                new ActionDescriptor(),
                new ModelStateDictionary());

            return new AuthorizationFilterContext(actionContext, new List<IFilterMetadata>(filters));
        }
    }
}
