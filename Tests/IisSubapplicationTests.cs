using System.Net;
using System.Security.Claims;
using AngleSharp;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Radzen;
using SAF.Components;
using SAF.Components.Layout;
using SAF.Data;
using SAF.Services.Abstractions;
using SAF.Services.Implementations;
using IConfiguration = Microsoft.Extensions.Configuration.IConfiguration;

namespace SAF.Tests;

[TestClass]
public class IisSubapplicationTests
{
    private static readonly Uri Origin = new("https://localhost");
    private const string CentralBase = "https://auth.example.test/central";
    private const string CookieName = ".Test.SAF.Shared";
    private const string SignInPath = "/_test/sign-in";
    private const string ProtectedPath = "/_test/protected";
    private const string RestrictedPath = "/_test/restricted";

    [DataTestMethod]
    [DataRow("", "")]
    [DataRow("", "client test")]
    [DataRow("/subapp", "")]
    [DataRow("/subapp", "client test")]
    public async Task ChallengePreservesTheOriginalPathAndQuery(string mount, string clientId)
    {
        await using var app = await StartHost(mount, clientId);
        using var client = CreateClient(app);
        var target = mount + ProtectedPath + "?x=%2F&y=two";

        using var challenge = await client.GetAsync(target);
        var login = LocalLocation(challenge, mount + "/Account/Login");
        Assert.AreEqual(target, QueryHelpers.ParseQuery(login.Query)["ReturnUrl"].ToString());

        using var redirect = await client.GetAsync(login.PathAndQuery);
        AssertCentralLogin(redirect, clientId, Origin.GetLeftPart(UriPartial.Authority) + target);
    }

    [DataTestMethod]
    [DataRow("", "")]
    [DataRow("", "client test")]
    [DataRow("/subapp", "")]
    [DataRow("/subapp", "client test")]
    public async Task LoginPreservesEncodedQueryAndFallsBackForMalformedQuery(string mount, string clientId)
    {
        await using var app = await StartHost(mount, clientId);
        using var client = CreateClient(app);
        var login = mount + "/Account/Login";
        var authority = Origin.GetLeftPart(UriPartial.Authority);
        const string validQuery = "?x=%7c+%25&x=%2F?";

        using var valid = await client.GetAsync(QueryHelpers.AddQueryString(login, "returnUrl", "home" + validQuery));
        AssertCentralLogin(valid, clientId, authority + mount + "/home" + validQuery);

        foreach (var malformedQuery in new[] { "?x=one|two", "?x=%7" })
        {
            using var rejected = await client.GetAsync(QueryHelpers.AddQueryString(login, "returnUrl", "home" + malformedQuery));
            AssertCentralLogin(rejected, clientId, authority + mount + "/");
        }
    }

    [DataTestMethod]
    [DataRow("", null, "/")]
    [DataRow("", "/Account/Login/?again=1", "/")]
    [DataRow("", "https://other.example.test/home", "/")]
    [DataRow("", "/home?x=%2F", "/home?x=%2F")]
    [DataRow("/subapp", null, "/subapp/")]
    [DataRow("/subapp", "~/home?x=%2F&y=two", "/subapp/home?x=%2F&y=two")]
    [DataRow("/subapp", "home?x=%2F", "/subapp/home?x=%2F")]
    [DataRow("/subapp", "https://localhost:443/subapp/home?x=%2F", "/subapp/home?x=%2F")]
    [DataRow("/subapp", "/subapp", "/subapp")]
    [DataRow("/subapp", "/subapp/", "/subapp/")]
    [DataRow("/subapp", "/other/home", "/subapp/")]
    [DataRow("/subapp", "/subapplication/home", "/subapp/")]
    [DataRow("/subapp", "https://other.example.test/subapp/home", "/subapp/")]
    [DataRow("/subapp", "http://localhost/subapp/home", "/subapp/")]
    [DataRow("/subapp", "https://localhost:444/subapp/home", "/subapp/")]
    [DataRow("/subapp", "/subapp/../home", "/subapp/")]
    [DataRow("/subapp", "/subapp/ambiguous%2fpath", "/subapp/")]
    [DataRow("/subapp", "/subapp/malformed%", "/subapp/")]
    [DataRow("/subapp", "/subapp/not<uri", "/subapp/")]
    [DataRow("/subapp", "/subapp/Account/%4Cogin?again=1", "/subapp/")]
    [DataRow("/subapp", "/subapp/Account/Logout", "/subapp/")]
    public async Task LoginSendsOnlyAnOwnAbsoluteReturn(string mount, string? input, string expected)
    {
        await using var app = await StartHost(mount);
        using var client = CreateClient(app);
        var loginPath = mount + "/Account/Login";
        if (input is not null)
            loginPath = QueryHelpers.AddQueryString(loginPath, "returnUrl", input);

        using var response = await client.GetAsync(loginPath);
        AssertCentralLogin(response, "", Origin.GetLeftPart(UriPartial.Authority) + expected);
    }

    [DataTestMethod]
    [DataRow("")]
    [DataRow("/subapp")]
    public async Task InteractiveEndpointsAndScriptsAreServedUnderTheMount(string mount)
    {
        await using var app = await StartHost(mount);
        using var client = CreateClient(app);
        var cookies = new CookieContainer();
        using var signIn = await client.GetAsync(mount + SignInPath);
        ApplySharedCookie(signIn, cookies, domain: null, expired: false);

        var pageUri = new Uri(Origin, mount + "/Account/AccessDenied");
        using var page = await GetWithCookies(client, pageUri.PathAndQuery, cookies);
        Assert.AreEqual(HttpStatusCode.OK, page.StatusCode);
        var html = await page.Content.ReadAsStringAsync();
        using var context = BrowsingContext.New();
        using var document = await context.OpenAsync(request => request.Address(pageUri.AbsoluteUri).Content(html));
        var documentBase = new Uri(document.BaseUri);

        // Aviso de circuito caído: blazor.web.js lo busca por id; sin él, una excepción
        // no controlada deja la página dibujada pero sin responder.
        Assert.IsNotNull(document.QuerySelector("#blazor-error-ui a.reload"), "blazor-error-ui");

        foreach (var resource in new[] { "app.css", "js/exportHelpers.js", "_framework/blazor.web.js" })
        {
            var target = new Uri(documentBase, resource);
            Assert.AreEqual(new Uri(Origin, mount + "/" + resource), target);
            using var response = await GetWithCookies(client, target.PathAndQuery, cookies);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, resource);
        }

        var negotiatePath = new Uri(documentBase, "_blazor/negotiate?negotiateVersion=1").PathAndQuery;
        Assert.AreEqual(mount + "/_blazor/negotiate?negotiateVersion=1", negotiatePath);
        using var request = new HttpRequestMessage(HttpMethod.Post, negotiatePath);
        request.Headers.TryAddWithoutValidation(HeaderNames.Cookie, cookies.GetCookieHeader(new Uri(Origin, negotiatePath)));
        using var negotiation = await client.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.OK, negotiation.StatusCode);
    }

    [DataTestMethod]
    [DataRow("", true)]
    [DataRow("", false)]
    [DataRow("/subapp", true)]
    [DataRow("/subapp", false)]
    public void LayoutUsesLocalPermissionKeysAndKeepsDeniedNavigationUnderTheMount(string mount, bool permitted)
    {
        using var context = new Bunit.TestContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var auth = context.AddTestAuthorization();
        auth.SetAuthorized("Test user");
        if (permitted)
            auth.SetClaims(new Claim("perms_json", """{"pages":[{"url":"/pagos","actions":[]}]}"""));

        var navigation = new MountedNavigation(mount, "pagos");
        context.Services.AddSingleton<NavigationManager>(navigation);
        context.Services.AddRadzenComponents();
        context.Services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        context.Services.AddSingleton<IPermissionService, PermissionService>();
        context.Services.AddSingleton<IPermissionVersionService, CurrentPermissionVersion>();

        var layout = context.RenderComponent<MainLayout>();

        Assert.AreEqual(permitted, layout.Instance.CanShowPage("/pagos"));
        Assert.AreEqual(new Uri(Origin, mount + (permitted ? "/pagos" : "/Account/AccessDenied")).AbsoluteUri,
            navigation.Uri);
    }

    [DataTestMethod]
    [DataRow("", null)]
    [DataRow("/subapp", null)]
    [DataRow("", "localhost")]
    [DataRow("/subapp", "localhost")]
    public async Task SessionRedirectsWithinMountAndLogoutExpiresTheSharedCookie(string mount, string? domain)
    {
        await using var app = await StartHost(mount, domain: domain);
        using var client = CreateClient(app);
        var cookies = new CookieContainer();

        using var signIn = await client.GetAsync(mount + SignInPath);
        ApplySharedCookie(signIn, cookies, domain, expired: false);

        using var landing = await GetWithCookies(client, mount + "/", cookies);
        Assert.AreEqual(mount + "/home", landing.Headers.Location?.OriginalString);
        Assert.AreEqual(HttpStatusCode.Redirect, landing.StatusCode);

        using var allowed = await GetWithCookies(client, mount + ProtectedPath, cookies);
        Assert.AreEqual(HttpStatusCode.NoContent, allowed.StatusCode);
        using var denied = await GetWithCookies(client, mount + RestrictedPath, cookies);
        LocalLocation(denied, mount + "/Account/AccessDenied");
        using var deniedPage = await GetWithCookies(client, mount + "/Account/AccessDenied", cookies);
        Assert.AreEqual(HttpStatusCode.OK, deniedPage.StatusCode);
        using var home = await GetWithCookies(client, mount + "/home", cookies);
        Assert.AreEqual(HttpStatusCode.OK, home.StatusCode);

        using var logout = await GetWithCookies(client, mount + "/Account/Logout", cookies);
        ApplySharedCookie(logout, cookies, domain, expired: true);
        Assert.AreEqual(HttpStatusCode.Redirect, logout.StatusCode);
        Assert.AreEqual(CentralBase + "/Account/Login", logout.Headers.Location?.OriginalString);

        using var afterLogout = await GetWithCookies(client, mount + ProtectedPath, cookies);
        LocalLocation(afterLogout, mount + "/Account/Login");
    }

    private static async Task<WebApplication> StartHost(string mount, string clientId = "", string? domain = null)
    {
        // In-memory HTTP transport only: no listeners or redirect following.
        // No appsettings, environment config, secrets, databases, warmup or real Auth.Web client.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(App).Assembly.GetName().Name,
            EnvironmentName = "SubapplicationTests",
            ContentRootPath = AppContext.BaseDirectory
        });
        builder.WebHost.UseTestServer();
        builder.WebHost.UseStaticWebAssets();
        builder.Logging.AddConsole();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AuthWeb:BaseUrl"] = CentralBase,
            ["AuthWeb:ClientId"] = clientId,
            ["SharedCookie:ApplicationName"] = "Synthetic-SAF",
            ["SharedCookie:Name"] = CookieName,
            ["SharedCookie:Domain"] = domain
        });
        builder.AddPresentation().AddSharedCookieAuth();
        builder.Services.AddDbContext<DataProtectionDbContext>(options =>
            options.UseInMemoryDatabase("SyntheticKeys"));
        builder.Services.AddScoped<IPermissionService, PermissionService>();
        builder.Services.AddSingleton<IPermissionVersionService, CurrentPermissionVersion>();
        builder.Services.AddHealthChecks();
        builder.Services.AddMemoryCache();

        var app = builder.Build();
        if (mount.Length != 0)
            app.UsePathBase(mount);
        app.UseRouting();
        app.UseSafPipeline().MapSafEndpoints();
        app.MapGet(SignInPath, async (HttpContext context) =>
        {
            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "Test user")], SafBuilderExtensions.SharedScheme);
            await context.SignInAsync(SafBuilderExtensions.SharedScheme, new ClaimsPrincipal(identity));
            return Results.NoContent();
        }).AllowAnonymous();
        app.MapGet(ProtectedPath, () => Results.NoContent()).RequireAuthorization();
        app.MapGet(RestrictedPath, () => Results.NoContent()).RequireAuthorization(policy => policy.RequireClaim("fixture:allow"));
        await app.StartAsync();
        return app;
    }

    private static HttpClient CreateClient(WebApplication app)
    {
        var client = app.GetTestClient();
        client.BaseAddress = Origin;
        return client;
    }

    private static Uri LocalLocation(HttpResponseMessage response, string expectedPath)
    {
        Assert.AreEqual(HttpStatusCode.Redirect, response.StatusCode);
        Assert.IsNotNull(response.Headers.Location);
        var location = new Uri(Origin, response.Headers.Location);
        Assert.AreEqual(Origin.GetLeftPart(UriPartial.Authority), location.GetLeftPart(UriPartial.Authority));
        Assert.AreEqual(expectedPath, location.AbsolutePath);
        return location;
    }

    private static void AssertCentralLogin(HttpResponseMessage response, string clientId, string returnUrl)
    {
        Assert.AreEqual(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location;
        Assert.IsNotNull(location);
        Assert.AreEqual(CentralBase + "/Account/Login", location.GetLeftPart(UriPartial.Path));
        var parameters = QueryHelpers.ParseQuery(location.Query);
        Assert.AreEqual(clientId, parameters["clientId"].ToString());
        Assert.AreEqual(returnUrl, parameters["returnUrl"].ToString());
    }

    private static void ApplySharedCookie(HttpResponseMessage response, CookieContainer jar, string? domain, bool expired)
    {
        var header = response.Headers.GetValues(HeaderNames.SetCookie)
            .Single(value => SetCookieHeaderValue.Parse(value).Name == CookieName);
        var cookie = SetCookieHeaderValue.Parse(header);
        Assert.AreEqual("/", cookie.Path.ToString());
        Assert.AreEqual(domain ?? "", cookie.Domain.ToString());
        if (expired)
            Assert.IsTrue(cookie.Expires < DateTimeOffset.UtcNow);
        jar.SetCookies(Origin, header);
        Assert.AreEqual(!expired, jar.GetCookies(Origin)[CookieName] is not null);
    }

    private static async Task<HttpResponseMessage> GetWithCookies(HttpClient client, string path, CookieContainer jar)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation(HeaderNames.Cookie, jar.GetCookieHeader(new Uri(Origin, path)));
        return await client.SendAsync(request);
    }

    private sealed class CurrentPermissionVersion : IPermissionVersionService
    {
        public Task<bool> IsVersionCurrentAsync(ClaimsPrincipal user) => Task.FromResult(true);
    }

    private sealed class MountedNavigation : NavigationManager
    {
        internal MountedNavigation(string mount, string page) =>
            Initialize(new Uri(Origin, mount + "/").AbsoluteUri, new Uri(Origin, mount + "/" + page).AbsoluteUri);

        protected override void NavigateToCore(string uri, NavigationOptions options) =>
            Uri = ToAbsoluteUri(uri).AbsoluteUri;
    }
}
