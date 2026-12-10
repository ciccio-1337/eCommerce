using System;
using System.IO;
using System.Linq;
using System.Threading.RateLimiting;
using eCommerce.Storefront.UI.Web.MVC;
using eCommerce.Storefront.UI.Web.MVC.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ModelBinding.Binders;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var builder = WebApplication.CreateBuilder(args);

// Fail closed if the host allow-list was left wide open outside development.
if (!builder.Environment.IsDevelopment())
{
    SecurityConfiguration.ValidateAllowedHosts(builder.Environment, builder.Configuration["AllowedHosts"]);
    SecurityConfiguration.ValidateDatabaseConnectionString(
        builder.Environment,
        builder.Configuration.GetConnectionString("DefaultConnection"));

    var publicBaseUrl = builder.Configuration["App:PublicBaseUrl"];

    if (string.IsNullOrWhiteSpace(publicBaseUrl)
        || !Uri.TryCreate(publicBaseUrl, UriKind.Absolute, out var publicBaseUri)
        || publicBaseUri.Scheme != Uri.UriSchemeHttps)
    {
        throw new InvalidOperationException(
            "App:PublicBaseUrl must be configured to an absolute HTTPS URL in non-development environments.");
    }
}

builder.Services.AddInfrastructure(builder.Configuration, builder.Environment);
builder.Services.AddRepositories();
builder.Services.AddApplicationServices();
builder.Services.AddHsts(SecurityConfiguration.ConfigureHsts);

// Persist data-protection keys so cookies and antiforgery tokens survive restarts
// and are shared by every instance behind the load balancer.
var keysPath = builder.Configuration["DataProtection:KeysPath"] ?? "keys";
var keysDirectory = new DirectoryInfo(Path.Combine(builder.Environment.ContentRootPath, keysPath));
keysDirectory.Create();

// The key ring is the most valuable persistence asset in the application: anyone
// who can read it can forge authentication/antiforgery cookies. Restrict the
// directory to the app user and encrypt the keys with the configured
// certificate. Outside development the certificate is mandatory (fail closed).
if (!OperatingSystem.IsWindows())
{
    try
    {
        File.SetUnixFileMode(
            keysDirectory.FullName,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
    catch (Exception ex)
    {
        throw new InvalidOperationException(
            $"Could not restrict permissions on the data-protection key directory '{keysDirectory.FullName}'.",
            ex);
    }
}

var dataProtection = builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(keysDirectory)
    .SetApplicationName("eCommerce");

var certificateThumbprint = SecurityConfiguration.ValidateDataProtectionKeyProtection(
    builder.Environment,
    builder.Configuration["DataProtection:CertificateThumbprint"]);

if (!string.IsNullOrEmpty(certificateThumbprint))
{
    dataProtection.ProtectKeysWithCertificate(certificateThumbprint);
}

// Trust forwarded headers only from configured proxies. When no proxy is
// configured the framework defaults (loopback) remain in place. If the
// deployment declares a proxy, require at least one trusted proxy/network so
// rate limiting cannot silently collapse into a single shared bucket.
var proxies = builder.Configuration.GetSection("ReverseProxy:KnownProxies")
    .GetChildren()
    .Select(section => section.Value)
    .Where(value => !string.IsNullOrWhiteSpace(value))
    .ToArray();

var networks = builder.Configuration.GetSection("ReverseProxy:KnownNetworks")
    .GetChildren()
    .Select(section => section.Value)
    .Where(value => !string.IsNullOrWhiteSpace(value))
    .ToArray();

SecurityConfiguration.ValidateForwardedHeadersConfiguration(
    builder.Environment,
    builder.Configuration.GetValue<bool>("ReverseProxy:Enabled"),
    proxies.Length,
    networks.Length);

// Fail closed on malformed entries. Clearing the framework defaults and then
// ignoring an unparsable value would leave both trust lists empty, which makes
// ForwardedHeadersMiddleware trust X-Forwarded-For from every client.
var (trustedProxies, trustedNetworks) = SecurityConfiguration.ParseForwardedHeaders(proxies, networks);

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;

    if (trustedProxies.Count > 0 || trustedNetworks.Count > 0)
    {
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();

        foreach (var proxy in trustedProxies)
        {
            options.KnownProxies.Add(proxy);
        }

        foreach (var network in trustedNetworks)
        {
            options.KnownIPNetworks.Add(network);
        }
    }
});

// Throttle credential endpoints by client IP. This complements Identity's
// per-account lockout and makes online guessing and lockout abuse expensive.
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    options.AddPolicy("auth", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));

    options.AddPolicy("registration", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 5,
                Window = TimeSpan.FromMinutes(10),
                QueueLimit = 0,
                AutoReplenishment = true
            }));

    // Product search and basket mutations are anonymous/cheap to script and
    // comparatively expensive on the server (expression-tree compilation plus
    // several queries). Throttle them per client IP.
    options.AddPolicy("catalog", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 120,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));

    // PayPal IPNs are anonymous and trigger an outbound verification request.
    // Throttle them per source address so the endpoint cannot be used to amplify
    // traffic against PayPal or to exhaust the server's connections.
    options.AddPolicy("ipn", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 60,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
});

// Secure by default: every endpoint requires an authenticated user unless it
// explicitly opts out with [AllowAnonymous]. New controllers can no longer
// silently become anonymous.
builder.Services.AddAuthorization(options =>
{
    options.FallbackPolicy = new AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .Build();
});

builder.Services.AddHostedService<AdminBootstrapper>();

builder.Services.AddControllersWithViews(options =>
{
    options.ModelBinderProviders.RemoveType<DateTimeModelBinderProvider>();
    options.Filters.Add(new AutoValidateAntiforgeryTokenAttribute());
}).AddNewtonsoftJson();

var app = builder.Build();

app.UseForwardedHeaders();

// Security headers must also cover redirects and error responses, so emit them
// before redirect/HSTS handling.
app.UseSecurityHeaders();

if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
    // Blazor WebAssembly debugging is launched directly by the IDE since .NET 11;
    // the old ws-proxy middleware and its inspectUri configuration are obsolete.
}
else
{
    app.UseExceptionHandler("/Home/Error");
    // The default HSTS value is 30 days.
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseBlazorFrameworkFiles();
app.UseStaticFiles();

var supportedCultures = new[] { "en-GB", "en-US", "it-IT" };
var localizationOptions = new RequestLocalizationOptions().SetDefaultCulture(supportedCultures[0])
    .AddSupportedCultures(supportedCultures)
    .AddSupportedUICultures(supportedCultures);

app.UseRequestLocalization(localizationOptions);
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllerRoute(name: "default", pattern: "{controller=Home}/{action=Index}/{id?}");
// The Blazor WASM shell is public; the backoffice API behind it is authorized.
app.MapFallbackToFile("index.html").AllowAnonymous();
app.Logger.LogInformation("Application Started");
app.Run();
