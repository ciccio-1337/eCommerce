using System;
using System.Linq;
using System.Net;
using eCommerce.Storefront.UI.Web.MVC.Infrastructure;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace eCommerce.Storefront.Tests.Infrastructure
{
    [TestClass]
    public class SecurityConfigurationTests
    {
        [TestMethod]
        public void RequireSecureCookies_IsTrueOutsideDevelopment()
        {
            Assert.IsTrue(SecurityConfiguration.RequireSecureCookies(EnvironmentNamed(Environments.Production)));
            Assert.IsTrue(SecurityConfiguration.RequireSecureCookies(EnvironmentNamed(Environments.Staging)));
        }

        [TestMethod]
        public void RequireSecureCookies_IsFalseInDevelopment()
        {
            Assert.IsFalse(SecurityConfiguration.RequireSecureCookies(EnvironmentNamed(Environments.Development)));
        }

        [TestMethod]
        public void ValidateDataProtectionKeyProtection_ReturnsTrimmedThumbprint()
        {
            var thumbprint = SecurityConfiguration.ValidateDataProtectionKeyProtection(
                EnvironmentNamed(Environments.Production),
                "  ABCDEF0123  ");

            Assert.AreEqual("ABCDEF0123", thumbprint);
        }

        [TestMethod]
        public void ValidateDataProtectionKeyProtection_AllowsMissingThumbprintInDevelopment()
        {
            var thumbprint = SecurityConfiguration.ValidateDataProtectionKeyProtection(
                EnvironmentNamed(Environments.Development),
                null);

            Assert.IsNull(thumbprint);
        }

        [TestMethod]
        public void ValidateDataProtectionKeyProtection_FailsClosedOutsideDevelopment()
        {
            Assert.ThrowsExactly<InvalidOperationException>(() =>
                SecurityConfiguration.ValidateDataProtectionKeyProtection(
                    EnvironmentNamed(Environments.Production),
                    "   "));

            Assert.ThrowsExactly<InvalidOperationException>(() =>
                SecurityConfiguration.ValidateDataProtectionKeyProtection(
                    EnvironmentNamed(Environments.Staging),
                    null));
        }

        [TestMethod]
        public void ValidateAllowedHosts_RejectsWildcardOutsideDevelopment()
        {
            Assert.ThrowsExactly<InvalidOperationException>(() =>
                SecurityConfiguration.ValidateAllowedHosts(
                    EnvironmentNamed(Environments.Production),
                    "*,example.com"));
        }

        [TestMethod]
        public void ValidateAllowedHosts_RejectsEmptyListOutsideDevelopment()
        {
            Assert.ThrowsExactly<InvalidOperationException>(() =>
                SecurityConfiguration.ValidateAllowedHosts(
                    EnvironmentNamed(Environments.Production),
                    "   "));
        }

        [TestMethod]
        public void ValidateAllowedHosts_AcceptsExplicitListOutsideDevelopment()
        {
            SecurityConfiguration.ValidateAllowedHosts(
                EnvironmentNamed(Environments.Production),
                "example.com;www.example.com");
        }

        [TestMethod]
        public void ValidateForwardedHeaders_FailsClosedWhenProxyEnabledWithoutTrustList()
        {
            Assert.ThrowsExactly<InvalidOperationException>(() =>
                SecurityConfiguration.ValidateForwardedHeadersConfiguration(
                    EnvironmentNamed(Environments.Production),
                    reverseProxyEnabled: true,
                    knownProxyCount: 0,
                    knownNetworkCount: 0));
        }

        [TestMethod]
        public void ValidateForwardedHeaders_AllowsDisabledProxyOrTrustedProxy()
        {
            SecurityConfiguration.ValidateForwardedHeadersConfiguration(
                EnvironmentNamed(Environments.Production),
                reverseProxyEnabled: false,
                knownProxyCount: 0,
                knownNetworkCount: 0);

            SecurityConfiguration.ValidateForwardedHeadersConfiguration(
                EnvironmentNamed(Environments.Production),
                reverseProxyEnabled: true,
                knownProxyCount: 1,
                knownNetworkCount: 0);
        }

        [TestMethod]
        public void ValidateForwardedHeaders_ExemptsDevelopment()
        {
            SecurityConfiguration.ValidateForwardedHeadersConfiguration(
                EnvironmentNamed(Environments.Development),
                reverseProxyEnabled: true,
                knownProxyCount: 0,
                knownNetworkCount: 0);
        }

        [TestMethod]
        public void ValidateDatabaseConnectionString_RequiresCertificateValidation()
        {
            Assert.ThrowsExactly<InvalidOperationException>(() =>
                SecurityConfiguration.ValidateDatabaseConnectionString(
                    EnvironmentNamed(Environments.Production),
                    "Host=db;Username=ecommerce;Password=secret;SSL Mode=Prefer"));

            Assert.ThrowsExactly<InvalidOperationException>(() =>
                SecurityConfiguration.ValidateDatabaseConnectionString(
                    EnvironmentNamed(Environments.Production),
                    "Host=db;Username=ecommerce;Password=secret;SSL Mode=Require"));
        }

        [TestMethod]
        public void ValidateDatabaseConnectionString_AcceptsVerifyFull()
        {
            SecurityConfiguration.ValidateDatabaseConnectionString(
                EnvironmentNamed(Environments.Production),
                "Host=db;Username=ecommerce;Password=secret;SSL Mode=VerifyFull");
        }

        [TestMethod]
        public void ValidateDatabaseConnectionString_ExemptsDevelopment()
        {
            SecurityConfiguration.ValidateDatabaseConnectionString(
                EnvironmentNamed(Environments.Development),
                "Host=db;Username=postgres;Password=secret");
        }

        [TestMethod]
        public void ConfigureHsts_SetsLongLivedSubdomainPreloadPolicy()
        {
            var options = new Microsoft.AspNetCore.HttpsPolicy.HstsOptions();

            SecurityConfiguration.ConfigureHsts(options);

            Assert.AreEqual(TimeSpan.FromDays(365), options.MaxAge);
            Assert.IsTrue(options.IncludeSubDomains);
            Assert.IsTrue(options.Preload);
        }

        [TestMethod]
        public void IsSensitiveTokenPath_MatchesTokenEndpoints()
        {
            Assert.IsTrue(SecurityConfiguration.IsSensitiveTokenPath("/AccountRegister/ConfirmEmail"));
            Assert.IsTrue(SecurityConfiguration.IsSensitiveTokenPath("/AccountRegister/ConfirmEmailChange"));
            Assert.IsTrue(SecurityConfiguration.IsSensitiveTokenPath("/AccountRegister/SetPassword"));
            Assert.IsFalse(SecurityConfiguration.IsSensitiveTokenPath("/AccountLogOn/LogOn"));
        }

        [TestMethod]
        public void ConfigureAdminCookie_IsSecurePrefixedAndScopedToApi()
        {
            var production = new CookieAuthenticationOptions();

            SecurityConfiguration.ConfigureAdminCookie(
                production,
                EnvironmentNamed(Environments.Production),
                TimeSpan.FromMinutes(30));

            StringAssert.StartsWith(production.Cookie.Name, "__Secure-");
            Assert.AreEqual("/api", production.Cookie.Path);
            Assert.IsTrue(production.Cookie.HttpOnly);
            Assert.AreEqual(SameSiteMode.Strict, production.Cookie.SameSite);
            Assert.AreEqual(CookieSecurePolicy.Always, production.Cookie.SecurePolicy);
        }

        [TestMethod]
        public void ConfigureAdminCookie_UsesAPlainNameInDevelopment()
        {
            var development = new CookieAuthenticationOptions();

            SecurityConfiguration.ConfigureAdminCookie(
                development,
                EnvironmentNamed(Environments.Development),
                TimeSpan.FromMinutes(30));

            Assert.AreEqual(SecurityConfiguration.AdminDevelopmentCookieName, development.Cookie.Name);
            Assert.IsFalse(development.Cookie.Name.StartsWith("__Secure-", StringComparison.Ordinal));
            Assert.AreEqual(CookieSecurePolicy.SameAsRequest, development.Cookie.SecurePolicy);
        }

        [TestMethod]
        public void ParseForwardedHeaders_AcceptsAddressesAndNetworks()
        {
            var (proxies, networks) = SecurityConfiguration.ParseForwardedHeaders(
                ["10.0.0.5", " 192.168.1.1 "],
                ["10.0.0.0/8", "2001:db8::/32"]);

            CollectionAssert.AreEqual(
                new[] { IPAddress.Parse("10.0.0.5"), IPAddress.Parse("192.168.1.1") },
                proxies.ToArray());
            Assert.AreEqual(2, networks.Count);
        }

        [TestMethod]
        public void ParseForwardedHeaders_ThrowsOnCidrInKnownProxies()
        {
            // Putting a range in KnownProxies is a common mistake; silently dropping
            // it would clear the framework defaults and trust every client header.
            Assert.ThrowsExactly<InvalidOperationException>(() =>
                SecurityConfiguration.ParseForwardedHeaders(["10.0.0.0/8"], []));
        }

        [TestMethod]
        public void ParseForwardedHeaders_ThrowsOnHostnameInKnownProxies()
        {
            Assert.ThrowsExactly<InvalidOperationException>(() =>
                SecurityConfiguration.ParseForwardedHeaders(["proxy.internal"], []));
        }

        [TestMethod]
        public void ParseForwardedHeaders_ThrowsOnUnparsableNetwork()
        {
            Assert.ThrowsExactly<InvalidOperationException>(() =>
                SecurityConfiguration.ParseForwardedHeaders([], ["not-a-network"]));
        }

        [TestMethod]
        public void ParseForwardedHeaders_IgnoresBlankEntries()
        {
            var (proxies, networks) = SecurityConfiguration.ParseForwardedHeaders(
                ["", "   "],
                [null, ""]);

            Assert.AreEqual(0, proxies.Count);
            Assert.AreEqual(0, networks.Count);
        }

        private static IHostEnvironment EnvironmentNamed(string environmentName)
        {
            var environment = new Mock<IHostEnvironment>();
            environment.SetupGet(x => x.EnvironmentName).Returns(environmentName);

            return environment.Object;
        }
    }
}
