using Microsoft.AspNetCore.DataProtection;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddControllersWithViews();
builder.Services.AddMemoryCache(); // holds the last SQL result for the Excel / CSV download

// SQL editor: saved connections are encrypted with Data Protection; its keys live in App_Data/keys (DPAPI-protected on Windows).
var dp = builder.Services.AddDataProtection().SetApplicationName("LocalDiskBrowser")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(builder.Environment.ContentRootPath, "App_Data", "keys")));
if (OperatingSystem.IsWindows()) dp.ProtectKeysWithDpapi();
builder.Services.AddSingleton<LocalDiskBrowser.Services.SqlConnStore>();
// SQL profiler: Extended Events sessions, dropped on stop / tab close / lease expiry / shutdown.
builder.Services.AddSingleton<LocalDiskBrowser.Services.SqlProfilerService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<LocalDiskBrowser.Services.SqlProfilerService>());

// Deploy API (api/deploy): stops / starts IIS pools. Authenticated by API key inside the controller.
builder.Services.AddSingleton<LocalDiskBrowser.Services.IisPoolService>();

// Swagger: documents ONLY the deploy API (the other /api routes are the app's own cookie + CSRF-header API).
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new Microsoft.OpenApi.Models.OpenApiInfo
    {
        Title = "Local Disk Browser - Deploy API",
        Version = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "1",
        Description = "Upload an archive, stop the IIS app pool, delete the deploy folder (except the excluded paths), unpack the archive, start the pool.\n\n"
            + "Click **Authorize** and enter the key from `Deploy:ApiKey` (sent as header `X-Deploy-Key`). The pool / path pair must be listed in `Deploy:Targets`.\n\n"
            + "Status codes: **200** deployed; **400** bad input or corrupt archive, nothing changed; **401** bad key; **403** pool / path not allowed; **409** a deploy to that pool is already running; "
            + "**500** failed after the pool was stopped (`poolRunning` tells whether it was started again, the folder may be partly deployed); **503** `Deploy:ApiKey` not configured. "
            + "The call returns when the whole deploy is finished."
    });
    c.DocInclusionPredicate((_, api) => api.ActionDescriptor.RouteValues["controller"] == "Deploy");
    c.AddSecurityDefinition("DeployKey", new Microsoft.OpenApi.Models.OpenApiSecurityScheme
    {
        Type = Microsoft.OpenApi.Models.SecuritySchemeType.ApiKey,
        In = Microsoft.OpenApi.Models.ParameterLocation.Header,
        Name = "X-Deploy-Key",
        Description = "Value of Deploy:ApiKey in appsettings.json"
    });
    c.AddSecurityRequirement(new Microsoft.OpenApi.Models.OpenApiSecurityRequirement
    {
        {
            new Microsoft.OpenApi.Models.OpenApiSecurityScheme { Reference = new Microsoft.OpenApi.Models.OpenApiReference { Type = Microsoft.OpenApi.Models.ReferenceType.SecurityScheme, Id = "DeployKey" } },
            Array.Empty<string>()
        }
    });
});

// Everything requires login except endpoints marked [AllowAnonymous] (the login page).
builder.Services.AddAuthentication(Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o =>
    {
        o.LoginPath = "/Account/Login";
        o.Cookie.Name = "ldb.auth";
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Strict;
        o.ExpireTimeSpan = TimeSpan.FromHours(8);
        o.SlidingExpiration = true;
        // API calls get a 401 instead of an HTML redirect so the page can react.
        o.Events.OnRedirectToLogin = ctx =>
        {
            if (ctx.Request.Path.StartsWithSegments("/api")) ctx.Response.StatusCode = 401;
            else ctx.Response.Redirect(ctx.RedirectUri);
            return Task.CompletedTask;
        };
    });
builder.Services.AddAuthorizationBuilder()
    .SetFallbackPolicy(new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());

var app = builder.Build();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}

// Unhandled exceptions go to logs/app-error.log (IIS stdout logging is off). Only time, path and the exception: no headers, bodies or cookies.
app.Use(async (ctx, next) =>
{
    try { await next(); }
    catch (Exception ex)
    {
        try
        {
            var dir = Path.Combine(app.Environment.ContentRootPath, "logs");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "app-error.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {ctx.Request.Method} {ctx.Request.Path}{Environment.NewLine}{ex}{Environment.NewLine}{Environment.NewLine}");
        }
        catch { /* logging must never hide the original error */ }
        throw;
    }
});

// Optional: only needed when NOT hosted by IIS/ANCM (which sets the base path itself).
if (app.Configuration["PathBase"] is { Length: > 0 } pathBase) app.UsePathBase(pathBase);

var allowedHosts = app.Configuration.GetSection("Security:AllowedHostNames").Get<string[]>() ?? Array.Empty<string>();

// This app can delete/modify any file the user can, so lock the API down:
// only accept localhost Host headers (DNS rebinding) and require a custom header on
// state-changing calls (a cross-site page cannot send it without a CORS preflight).
app.Use(async (ctx, next) =>
{
    var host = ctx.Request.Host.Host;
    var local = host == "localhost" || host == "127.0.0.1" || host == "[::1]" || host == "::1";
    if (!local && !allowedHosts.Contains("*") && !allowedHosts.Contains(host, StringComparer.OrdinalIgnoreCase))
    {
        ctx.Response.StatusCode = 403;
        return;
    }
    // api/deploy is exempt: it uses no cookie (so no CSRF risk) and CI scripts authenticate with the X-Deploy-Key header.
    if (ctx.Request.Path.StartsWithSegments("/api") && !ctx.Request.Path.StartsWithSegments("/api/deploy")
        && !HttpMethods.IsGet(ctx.Request.Method)
        && ctx.Request.Headers["X-Requested-With"] != "LocalDiskBrowser")
    {
        ctx.Response.StatusCode = 403;
        return;
    }
    await next();
});

app.UseStaticFiles();

app.UseRouting();

app.UseAuthentication();
app.UseAuthorization();

// Swagger page and JSON need the normal login (cookie), like the rest of the site.
app.Use(async (ctx, next) =>
{
    if (ctx.Request.Path.StartsWithSegments("/swagger") && ctx.User.Identity?.IsAuthenticated != true)
    {
        await Microsoft.AspNetCore.Authentication.AuthenticationHttpContextExtensions.ChallengeAsync(ctx);
        return;
    }
    await next();
});
app.UseSwagger(o => o.PreSerializeFilters.Add((doc, req) =>
{
    // The app lives under a sub-path (/Deployer): without this "Try it out" would call /api/deploy at the site root.
    doc.Servers = new List<Microsoft.OpenApi.Models.OpenApiServer> { new() { Url = req.PathBase.HasValue ? req.PathBase.Value : "/" } };
}));
app.UseSwaggerUI(o =>
{
    o.SwaggerEndpoint("v1/swagger.json", "Deploy API v1"); // relative, so it works under the sub-path
    o.DocumentTitle = "Deploy API";
});

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

app.Run();
