using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using tickets.Data;
using tickets.Models;
using tickets.Services;

var builder = WebApplication.CreateBuilder(args);

// When deployed to the cloud (Azure sets WEBSITE_SITE_NAME), let the host choose
// the port/binding. Locally, run on a fixed port for the one-click desktop launch.
var isCloud = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WEBSITE_SITE_NAME"));
if (!isCloud)
{
    builder.WebHost.UseUrls("http://localhost:5095");
}

builder.Services.AddControllersWithViews()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
    });

builder.Services.AddCors(options =>
{
    options.AddPolicy("ReactDev", policy =>
    {
        policy.WithOrigins("http://localhost:3000", "https://localhost:3000")
              .AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials();
    });
});

// Rate limiting — stricter window for auth and email endpoints, general window
// for the rest of the API. Every limiter is partitioned per caller: a single
// unpartitioned bucket would mean one noisy client could burn the whole app's
// allowance and lock everybody else out of logging in.
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    // Signed-in callers are tracked by user id so sharing an office NAT with
    // someone else doesn't cost you your budget; anonymous ones by remote IP.
    static RateLimitPartition<string> PerCaller(HttpContext context, int permitLimit)
    {
        var key = context.User.Identity?.IsAuthenticated == true
            ? "user:" + context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value
            : "ip:" + (context.Connection.RemoteIpAddress?.ToString() ?? "unknown");

        return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = permitLimit,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        });
    }

    options.AddPolicy("auth", context => PerCaller(context, permitLimit: 10));
    options.AddPolicy("email", context => PerCaller(context, permitLimit: 5));

    // The general API budget applies to every /api call, including the ones
    // that also carry a stricter policy. Everything else (views, static files)
    // is left alone.
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
        context.Request.Path.StartsWithSegments("/api")
            ? PerCaller(context, permitLimit: 120)
            : RateLimitPartition.GetNoLimiter("unlimited"));
});

// Output caching for public, non-user-specific lists.
builder.Services.AddOutputCache();

// Audit trail for security-relevant actions.
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<IAuditService, AuditService>();

builder.Services.AddDbContext<AppDb>(options =>
    options.UseSqlServer(
        builder.Configuration.GetConnectionString("DefaultConnection"),
        // Azure SQL serverless auto-pauses when idle; retry transient failures
        // (including the ~30-60s "database waking up" window) instead of crashing.
        sql => sql.EnableRetryOnFailure(
            maxRetryCount: 10,
            maxRetryDelay: TimeSpan.FromSeconds(20),
            errorNumbersToAdd: null)));

builder.Services.AddIdentity<AppUser, IdentityRole>(options =>
{
    options.User.RequireUniqueEmail = true;

    options.Password.RequiredLength = 6;
    options.Password.RequireDigit = true;
    options.Password.RequireUppercase = false;
    options.Password.RequireLowercase = false;
    options.Password.RequireNonAlphanumeric = false;

    // Lock an account for 5 minutes after 5 failed login attempts (anti-brute-force).
    options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
    options.Lockout.MaxFailedAccessAttempts = 5;
    options.Lockout.AllowedForNewUsers = true;
})
.AddEntityFrameworkStores<AppDb>()
.AddDefaultTokenProviders();

builder.Services.ConfigureApplicationCookie(options =>
{
    options.LoginPath = "/Account/Login";
    options.AccessDeniedPath = "/Account/Login";

    options.Cookie.HttpOnly = true;
    // Lax keeps the cookie off cross-site POSTs, which is what stops a third
    // party site from driving the cookie-authenticated JSON API on a user's behalf.
    options.Cookie.SameSite = SameSiteMode.Lax;
    // Require HTTPS for the auth cookie in the cloud, where TLS is terminated
    // for us. Locally the desktop launch is plain http://localhost, so there
    // the cookie has to keep following the request scheme or login breaks.
    options.Cookie.SecurePolicy = isCloud
        ? CookieSecurePolicy.Always
        : CookieSecurePolicy.SameAsRequest;

    // Return 401/403 for API requests instead of redirecting to login page
    options.Events.OnRedirectToLogin = context =>
    {
        if (context.Request.Path.StartsWithSegments("/api"))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        }
        context.Response.Redirect(context.RedirectUri);
        return Task.CompletedTask;
    };
    options.Events.OnRedirectToAccessDenied = context =>
    {
        if (context.Request.Path.StartsWithSegments("/api"))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        }
        context.Response.Redirect(context.RedirectUri);
        return Task.CompletedTask;
    };
});

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    // API callers get JSON in the shape the SPA already parses (an array of
    // messages); page requests keep re-executing into the error view.
    app.UseWhen(context => context.Request.Path.StartsWithSegments("/api"), branch =>
        branch.UseExceptionHandler(new ExceptionHandlerOptions
        {
            ExceptionHandler = async context =>
            {
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                await context.Response.WriteAsJsonAsync(
                    new[] { "Something went wrong. Please try again." });
            }
        }));

    app.UseWhen(context => !context.Request.Path.StartsWithSegments("/api"), branch =>
        branch.UseExceptionHandler("/Home/Error"));

    app.UseHsts();
}

// Baseline security headers. Everything the app loads is served from its own
// origin apart from TMDB poster images and YouTube trailer embeds, so the
// policy names exactly those and nothing else.
app.Use(async (context, next) =>
{
    var headers = context.Response.Headers;
    headers["Content-Security-Policy"] =
        "default-src 'self'; " +
        "base-uri 'self'; " +
        "object-src 'none'; " +
        "frame-ancestors 'none'; " +
        "form-action 'self'; " +
        "script-src 'self'; " +
        // Bootstrap and the theme ship as stylesheets, but component-level
        // inline styles still need to be allowed.
        "style-src 'self' 'unsafe-inline'; " +
        "img-src 'self' data:; " +
        "font-src 'self' data:; " +
        "connect-src 'self'; " +
        "frame-src https://www.youtube-nocookie.com https://www.youtube.com";
    headers["X-Content-Type-Options"] = "nosniff";
    headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    headers["X-Frame-Options"] = "DENY";
    headers["Permissions-Policy"] = "geolocation=(), microphone=(), camera=()";
    await next();
});

app.UseStaticFiles();

if (app.Environment.IsDevelopment())
{
    app.UseCors("ReactDev");
}

app.UseRouting();

app.UseOutputCache();

app.UseAuthentication();

// After authentication, so the limiter can see who the caller is and give each
// signed-in user their own bucket; before authorization, so a flood is turned
// away before it does any real work.
app.UseRateLimiter();

app.UseAuthorization();

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

// Serve the React SPA. Redirect bare "/app" to the index file; the client-side
// catch-all route then lands the user on the home screen. (Redirecting to "/app/"
// instead would loop, since routing treats "/app" and "/app/" as the same route.)
app.MapGet("/app", () => Results.Redirect("/app/index.html"));
app.MapFallbackToFile("/app/{**slug}", "app/index.html");

// Apply any pending EF Core migrations on startup so a fresh cloud database
// builds all its tables automatically. No-op locally when already up to date.
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDb>();
    await db.Database.MigrateAsync();
}

await SeedData.CreateAdminAsync(app);
await SeedData.SeedScreeningsAsync(app);

// Auto-open the browser only for the local desktop launch, never on a server.
if (!isCloud)
{
    app.Lifetime.ApplicationStarted.Register(() =>
    {
        Task.Delay(1000).ContinueWith(_ =>
            System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo("http://localhost:5095/app") { UseShellExecute = true }));
    });
}

app.Run();
